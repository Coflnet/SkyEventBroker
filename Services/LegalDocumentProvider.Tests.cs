using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.EventBroker.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;

namespace Coflnet.Sky.EventBroker.Services;

public class LegalDocumentProviderTests
{
    private const string Origin = "https://coflnet.com";
    private const string CurrentVersion = "2026-09-30";
    private const string ArchivedVersion = "2026-09-04";
    private const string ArchivedEnglish = $"{Origin}/legal/withdrawal-en-{ArchivedVersion}.md";
    private static readonly byte[] ArchivedContent = Encoding.UTF8.GetBytes("archived withdrawal");
    private static readonly string ArchivedHash = HashOf(ArchivedContent);

    [Test]
    public void LegalAssetClientDoesNotFollowRedirectsBeyondTheValidatedOrigin()
    {
        var services = new ServiceCollection();
        LegalDocumentProvider.Register(services);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpMessageHandlerFactory>();
        var handler = factory.CreateHandler(nameof(LegalDocumentProvider));
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler;
        Assert.That(((HttpClientHandler)handler).AllowAutoRedirect, Is.False);
    }

    [Test]
    public void Get_BeforeFirstLoadReportsDocumentsNotLoaded()
    {
        var provider = new LegalDocumentProvider(null, null, null);
        var failure = Assert.Throws<PurchaseConfirmationException>(() => provider.Get("en", "skycofl"));
        Assert.That(failure.Reason, Is.EqualTo("documents_not_loaded"));
    }

    [TestCase("skycofl")]
    [TestCase("expertMarketplace")]
    [TestCase("bazaarPro")]
    public async Task Get_ReturnsEveryConfirmationAgreementWithItsHash(string agreementId)
    {
        var (provider, _) = await LoadedProvider();

        var documents = provider.Get("en", agreementId);

        Assert.That(documents.AgreementId, Is.EqualTo(agreementId));
        Assert.That(documents.AgreementHash, Is.EqualTo(HashOf(DescriptorFor(agreementId))));
        Assert.That(documents.AgreementDocuments, Has.Count.EqualTo(1));
        Assert.That(documents.Withdrawal.Key, Is.EqualTo("withdrawal"));
    }

    [Test]
    public async Task Get_UnknownAgreementStillThrows()
    {
        var (provider, _) = await LoadedProvider();

        var failure = Assert.Throws<PurchaseConfirmationException>(() => provider.Get("en", "somethingElse"));
        Assert.That(failure.Reason, Is.EqualTo(PurchaseConfirmationFailure.DocumentsNotLoaded));
    }

    [Test]
    public async Task CurrentAndLegacyPurchasesReuseLoadedWithdrawal()
    {
        var (provider, handler) = await LoadedProvider();
        var current = provider.Get("en", "skycofl");

        foreach (var payment in new[] { Payment(CurrentVersion, current.Withdrawal.Hash), new PaymentEvent() })
        {
            Assert.That(await provider.GetForPurchase("en", "skycofl", payment), Is.SameAs(current));
        }

        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task StaleManifestOnlyDefersMismatchedPurchases()
    {
        var (provider, _) = await LoadedProvider(retrySeconds: 1);
        var current = provider.Get("en", "skycofl");
        var matching = Payment(CurrentVersion, current.Withdrawal.Hash);
        // LoadedProvider stops refreshes after the first successful load.
        await Task.Delay(TimeSpan.FromSeconds(2.1));

        var documents = await provider.GetForPurchase("en", "skycofl", matching);
        Assert.DoesNotThrow(() => PurchaseConfirmationEmailService.ValidateAgreement(matching, documents));
        foreach (var payment in new PaymentEvent[]
        {
            new() { AgreementId = "skycofl", AgreementHash = "wrong" },
            new() { TermsAcceptanceHash = "wrong" },
            Payment(CurrentVersion, "wrong"),
            Payment()
        })
        {
            var stale = await provider.GetForPurchase("en", "skycofl", payment);
            var failure = Assert.Throws<PurchaseConfirmationException>(() =>
                PurchaseConfirmationEmailService.ValidateAgreement(payment, stale));
            Assert.That(failure.Reason, Is.EqualTo("documents_not_loaded"));
        }
    }

    [Test]
    public async Task HistoricalWithdrawalIsVerifiedAndCachedForThePurchaseLocale()
    {
        var (provider, handler) = await LoadedProvider();
        var germanUrl = $"{Origin}/legal/withdrawal-de-{ArchivedVersion}.md";
        handler.Files[germanUrl] = ArchivedContent;
        var payment = Payment(ArchivedVersion, ArchivedHash.ToUpperInvariant());

        var documents = await provider.GetForPurchase("de-DE", "bazaarPro", payment);
        var repeat = await provider.GetForPurchase("de", "bazaarPro", payment);
        var english = await provider.GetForPurchase("en-US", "bazaarPro", payment);

        Assert.That(documents.AgreementId, Is.EqualTo("bazaarPro"));
        Assert.That(documents.Withdrawal.Version, Is.EqualTo(ArchivedVersion));
        Assert.That(documents.Withdrawal.Content, Is.EqualTo(ArchivedContent));
        Assert.That(documents.Withdrawal.Url, Is.EqualTo(germanUrl));
        Assert.That(repeat.Withdrawal, Is.SameAs(documents.Withdrawal));
        Assert.That(english.Withdrawal.Version, Is.EqualTo(CurrentVersion));
        Assert.That(handler.Requests, Is.EqualTo(new[] { germanUrl, ArchivedEnglish }));
        Assert.DoesNotThrow(() => PurchaseConfirmationEmailService.ValidateAgreement(payment, documents));
        using var message = PurchaseConfirmationEmailService.CreateMessage(
            new ConfigurationBuilder().Build(), "buyer@example.test", "de", payment, documents);
        var attachment = message.Attachments[documents.AgreementDocuments.Count];
        Assert.That(attachment.Name, Is.EqualTo($"withdrawal-de-{ArchivedVersion}.md"));
        using var bytes = new System.IO.MemoryStream();
        await attachment.ContentStream.CopyToAsync(bytes);
        Assert.That(bytes.ToArray(), Is.EqualTo(ArchivedContent));
    }

    [Test]
    public async Task MissingOrTamperedArchiveRemainsAMismatchAndCanBeFetchedAgain()
    {
        var (provider, handler) = await LoadedProvider();
        var payment = Payment();

        AssertWithdrawalMismatch(payment, await provider.GetForPurchase("en", "skycofl", payment));
        handler.Files[ArchivedEnglish] = Encoding.UTF8.GetBytes("tampered");
        AssertWithdrawalMismatch(payment, await provider.GetForPurchase("en", "skycofl", payment));
        handler.Files[ArchivedEnglish] = ArchivedContent;
        var documents = await provider.GetForPurchase("en", "skycofl", payment);

        Assert.That(documents.Withdrawal.Content, Is.EqualTo(ArchivedContent));
        Assert.That(handler.Requests, Has.Count.EqualTo(3));
    }

    [TestCase("../../evil", 64)]
    [TestCase("2026-09-04/../x", 64)]
    [TestCase("2026-09-04%2F", 64)]
    [TestCase("2026-09-04\n", 64)]
    [TestCase(ArchivedVersion, 63)]
    [TestCase(CurrentVersion, 64)]
    public async Task UnusableArchivedIdentityDoesNotFetch(string version, int hashLength)
    {
        var (provider, handler) = await LoadedProvider();
        var payment = Payment(version, new string('b', hashLength));

        AssertWithdrawalMismatch(payment, await provider.GetForPurchase("en", "skycofl", payment));

        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task ArchiveHostFailureIsTransient()
    {
        var (provider, handler) = await LoadedProvider();
        handler.ArchiveStatusCode = HttpStatusCode.ServiceUnavailable;

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["SMTP_HOST"] = "127.0.0.1", ["SMTP_PORT"] = "1", ["SMTP_USER"] = "u", ["SMTP_PASSWORD"] = "p"
        }).Build();
        var service = new PurchaseConfirmationEmailService(
            config, NullLogger<PurchaseConfirmationEmailService>.Instance, provider);
        var failure = Assert.ThrowsAsync<PurchaseConfirmationException>(() =>
            service.SendAsync("buyer@example.test", "en", Payment()));

        Assert.That(PurchaseConfirmationFailure.Classify(failure),
            Is.EqualTo((PurchaseConfirmationFailure.DocumentsNotLoaded, PurchaseConfirmationFailureKind.Transient)));
    }

    [TestCase($"{Origin}/legal/custom-name.md", true)]
    [TestCase("https://example.com/legal/custom-name.md", false)]
    [TestCase("https://coflnet.com:444/legal/custom-name.md", false)]
    [TestCase("http://coflnet.com/legal/custom-name.md", false)]
    [TestCase("https://test@coflnet.com/legal/custom-name.md", false)]
    public async Task ManifestArchiveEntryRequiresSameOrigin(string url, bool accepted)
    {
        var (provider, handler) = await LoadedProvider(ManifestArchive(url, ArchivedHash));
        handler.Files[url] = ArchivedContent;

        var documents = await provider.GetForPurchase("en", "skycofl", Payment());

        Assert.That(documents.Withdrawal.Version, Is.EqualTo(accepted ? ArchivedVersion : CurrentVersion));
        Assert.That(handler.Requests, Is.EqualTo(accepted ? new[] { url } : Array.Empty<string>()));
    }

    [Test]
    public async Task ManifestArchiveEntryRequiresListedHashToMatchThePurchase()
    {
        var (provider, handler) = await LoadedProvider(ManifestArchive(ArchivedEnglish, new string('b', 64)));
        handler.Files[ArchivedEnglish] = ArchivedContent;

        AssertWithdrawalMismatch(Payment(), await provider.GetForPurchase("en", "skycofl", Payment()));

        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task ArchiveCacheEvictsTheOldestEntryAfter32Downloads()
    {
        var (provider, handler) = await LoadedProvider();
        handler.Files[ArchivedEnglish] = ArchivedContent;
        await provider.GetForPurchase("en", "skycofl", Payment());
        for (var index = 0; index < 32; index++)
        {
            var version = $"previous-{index}";
            handler.Files[$"{Origin}/legal/withdrawal-en-{version}.md"] = ArchivedContent;
            await provider.GetForPurchase("en", "skycofl", Payment(version));
        }

        await provider.GetForPurchase("en", "skycofl", Payment());

        Assert.That(handler.Requests.FindAll(url => url == ArchivedEnglish), Has.Count.EqualTo(2));
    }

    private static PaymentEvent Payment(string version = ArchivedVersion, string hash = null) =>
        new() { WithdrawalVersion = version, WithdrawalSha256 = hash ?? ArchivedHash };

    private static void AssertWithdrawalMismatch(PaymentEvent payment, LegalDocuments documents)
    {
        var failure = Assert.Throws<PurchaseConfirmationException>(() =>
            PurchaseConfirmationEmailService.ValidateAgreement(payment, documents));
        Assert.That(failure.Reason, Is.EqualTo(PurchaseConfirmationFailure.WithdrawalMismatch));
    }

    private static object ManifestArchive(string url, string hash) => new[]
    {
        new { version = ArchivedVersion, locales = new { en = new { url, sha256 = hash } } }
    };

    private static async Task<(LegalDocumentProvider Provider, ManifestHandler Handler)> LoadedProvider(
        object archive = null, int retrySeconds = 300)
    {
        var handler = new ManifestHandler(archive);
        var config = new ConfigurationManager { ["LEGAL_MANIFEST_RETRY_SECONDS"] = retrySeconds.ToString() };
        var provider = new LegalDocumentProvider(
            new StubFactory(handler),
            config,
            new TestEnvironment());
        await provider.StartAsync(CancellationToken.None);
        provider.Get("en", "skycofl");
        await provider.StopAsync(CancellationToken.None);
        handler.Requests.Clear();
        return (provider, handler);
    }

    private static byte[] DescriptorFor(string agreementId) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            kind = "coflnet-legal-agreement-node",
            id = agreementId,
            type = "service"
        }));

    private static string HashOf(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private sealed class ManifestHandler : HttpMessageHandler
    {
        private static readonly byte[] Text = Encoding.UTF8.GetBytes("document");
        private static readonly string TextHash = HashOf(Text);
        private static readonly string AcceptanceHash = HashOf(Encoding.UTF8.GetBytes(
            $"version=v1\nen={TextHash}\nde={TextHash}\n"));

        public Dictionary<string, byte[]> Files { get; } = [];
        public List<string> Requests { get; } = [];
        public HttpStatusCode ArchiveStatusCode { get; set; } = HttpStatusCode.NotFound;

        public ManifestHandler(object archive)
        {
            Files[$"{Origin}/legal/manifest.json"] = Manifest(archive);
            foreach (var id in new[] { "skycofl", "expertMarketplace", "bazaarPro" })
            {
                var descriptor = DescriptorFor(id);
                Files[$"{Origin}/legal/agreements/{HashOf(descriptor)}.json"] = descriptor;
            }
            foreach (var language in new[] { "en", "de" })
            {
                Files[$"{Origin}/legal/doc-{language}.md"] = Text;
                Files[$"{Origin}/legal/withdrawal-{language}-{CurrentVersion}.md"] = Text;
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri.AbsoluteUri;
            Requests.Add(url);
            return Task.FromResult(Files.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(ArchiveStatusCode));
        }

        private static byte[] Manifest(object archive)
        {
            var locales = new
            {
                en = new { url = $"{Origin}/legal/doc-en.md", sha256 = TextHash },
                de = new { url = $"{Origin}/legal/doc-de.md", sha256 = TextHash }
            };
            var agreements = new Dictionary<string, object>();
            foreach (var id in new[] { "skycofl", "expertMarketplace", "bazaarPro" })
            {
                var hash = HashOf(DescriptorFor(id));
                agreements[id] = new
                {
                    agreementHash = hash,
                    agreementUrl = $"{Origin}/legal/agreements/{hash}.json",
                    resolvedDocuments = new[] { new { key = "terms", version = "v1", acceptanceHash = AcceptanceHash } }
                };
            }
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                agreementTreeVersion = 1,
                source = Origin + "/",
                documents = new Dictionary<string, object>
                {
                    ["terms"] = new { title = "Terms", version = "v1", acceptanceHash = AcceptanceHash, locales },
                    ["withdrawal"] = new
                    {
                        title = "Withdrawal",
                        version = CurrentVersion,
                        locales = new Dictionary<string, object>
                        {
                            ["en"] = new { url = $"{Origin}/legal/withdrawal-en-{CurrentVersion}.md", sha256 = TextHash },
                            ["de"] = new { url = $"{Origin}/legal/withdrawal-de-{CurrentVersion}.md", sha256 = TextHash }
                        },
                        archive
                    }
                },
                agreements
            });
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.That(name, Is.EqualTo(nameof(LegalDocumentProvider)));
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
