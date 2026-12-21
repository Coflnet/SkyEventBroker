using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.EventBroker.Models;
using Coflnet.Sky.Indexer.Client.Api;
using Coflnet.Sky.Indexer.Client.Client;
using Coflnet.Sky.Indexer.Client.Model;
using Coflnet.Sky.Settings.Client.Api;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.EventBroker.Services;

public class MessageServiceTests
{
    [Test]
    public async Task CleanDb_DeletesOneBatchAndItsOrphanedRelations()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();

        for (var i = 0; i <= MessageService.CleanupBatchSize; i++)
            db.Messages.Add(CreateStoredMessage(storeIfOffline: false));
        await db.SaveChangesAsync();
        await db.Messages.ExecuteUpdateAsync(update => update
            .SetProperty(message => message.Timestamp, DateTime.UtcNow.AddDays(-31)));

        var service = CreateService(db, Mock.Of<IUserApi>());

        Assert.That(await service.CleanDb(), Is.EqualTo(MessageService.CleanupBatchSize));
        Assert.That(await db.Messages.CountAsync(), Is.EqualTo(1));
        Assert.That(await db.Set<Models.Settings>().CountAsync(), Is.EqualTo(1));
        Assert.That(await db.Set<Models.User>().CountAsync(), Is.EqualTo(1));
        Assert.That(await service.CleanDb(), Is.EqualTo(1));
        Assert.That(await db.Messages.CountAsync(), Is.Zero);
        Assert.That(await db.Set<Models.Settings>().CountAsync(), Is.Zero);
        Assert.That(await db.Set<Models.User>().CountAsync(), Is.Zero);
    }

    [TestCase("""{"hover":"§5lore","legacy":"ignored"}""", "§5lore")]
    [TestCase("""{"Kind":1,"ChatBatch":["synthetic"]}""", null)]
    [TestCase("""{"hover":"  "}""", null)]
    [TestCase("""{"hover":12}""", null)]
    [TestCase("""[{"hover":"nested"}]""", null)]
    [TestCase("null", null)]
    public void SerializeInGameMessage_OnlyPublishesExplicitHttpHover(string data, string expectedHover)
    {
        var body = System.Text.Json.JsonSerializer.Deserialize<MessageContainer>($$"""{"Message":"m","Data":{{data}}}""");
        var originalData = body.Data;

        var published = Newtonsoft.Json.Linq.JObject.Parse(MessageService.SerializeInGameMessage(body));

        Assert.That((string)published["Message"], Is.EqualTo("m"));
        if (expectedHover == null)
            Assert.That(published["Data"].Type, Is.EqualTo(Newtonsoft.Json.Linq.JTokenType.Null));
        else
        {
            Assert.That(published["Data"].Children().Count(), Is.EqualTo(1));
            Assert.That((string)published["Data"]["hover"], Is.EqualTo(expectedHover));
        }
        Assert.That(body.Data, Is.SameAs(originalData));
    }

    [Test]
    public void SerializeInGameMessage_PreservesNativeBrokerData()
    {
        var body = new MessageContainer { Data = new Dictionary<string, string> { ["amount"] = "12" } };

        var published = Newtonsoft.Json.Linq.JObject.Parse(MessageService.SerializeInGameMessage(body));

        Assert.That((string)published["Data"]["amount"], Is.EqualTo("12"));
    }

    [Test]
    public async Task CleanDb_PreservesOfflineAndScheduledMessages()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var expired = CreateStoredMessage(storeIfOffline: false);
        var offline = CreateStoredMessage(storeIfOffline: true);
        var oldest = CreateStoredMessage(storeIfOffline: true);
        var scheduled = new MessageSchedule
        {
            Message = CreateStoredMessage(storeIfOffline: false),
            ScheduledTime = DateTime.UtcNow.AddDays(1),
            UserId = "scheduled"
        };
        db.AddRange(expired, offline, oldest, scheduled);
        await db.SaveChangesAsync();
        var twoMinutesAgo = DateTime.UtcNow.AddMinutes(-2);
        await db.Messages.Where(message => message.Id == expired.Id
                || message.Id == offline.Id
                || message.Id == scheduled.Message.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(
                message => message.Timestamp, twoMinutesAgo));
        await db.Messages.Where(message => message.Id == oldest.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(
                message => message.Timestamp, DateTime.UtcNow.AddDays(-31)));

        var service = CreateService(db, Mock.Of<IUserApi>());

        Assert.That(await service.CleanDb(), Is.EqualTo(2));
        var remaining = await db.Messages.AsNoTracking().Select(message => message.Id).ToListAsync();
        Assert.That(remaining, Is.EquivalentTo(new[] { offline.Id, scheduled.Message.Id }));
        Assert.That(await db.ScheduledMessages.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task NewPayment_NoEmailAnywhere_EnqueuesForLaterRetry()
    {
        // Regression test: NewPayment used to drop the purchase confirmation entirely (and log
        // an error) when no email could be found anywhere. But delivery of the purchased good
        // matters more than the receipt email, and FinishPurchase is gated on a
        // PurchaseConfirmationDelivery row existing at all - dropping it meant the buyer was
        // charged and never supplied. The row must always be enqueued, with a null Recipient so
        // PurchaseConfirmationDeliveryService resolves and retries it later.
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GoogleUser)null);
        var service = CreateService(db, userApi.Object);

        var payment = new PaymentEvent
        {
            UserId = "42",
            PaymentProvider = "coingate",
            PaymentProviderTransactionId = "pi_no_email"
        };

        Assert.DoesNotThrowAsync(() => service.NewPayment(payment));
        var delivery = await db.PurchaseConfirmationDeliveries.SingleAsync();
        Assert.That(delivery.Recipient, Is.Null);
    }

    [Test]
    public async Task NewPayment_IndexerThrowsUserNotFound_DoesNotThrowAndStillEnqueues()
    {
        // Regression test for the actual production incident: the indexer does not return null
        // for an unknown user, it throws Coflnet.Sky.Indexer.Client.Client.ApiException
        // ("user_not_found") - a mode the pre-existing NoEmailAnywhere test above never exercised
        // because it mocked a null *return*. That unguarded throw happened one line before the
        // graceful "no email" handling could ever run, propagated out of NewPayment into the
        // un-caught payments Kafka consumer, and poisoned the partition (redelivered every ~3.2s
        // forever, since EnableAutoCommit=false and the offset only commits after a successful
        // batch) - which is exactly how one paid Expert Config purchase was charged and never
        // supplied. This is why it shipped: the happy-path-ish "return null" mock looked like
        // adequate coverage for "user has no email" but never touched the throwing code path.
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException(
                404, "Error calling UserEmailGet: User not found (, user_not_found)"));
        var service = CreateService(db, userApi.Object);

        var payment = new PaymentEvent
        {
            UserId = "42",
            PaymentProvider = "coingate",
            PaymentProviderTransactionId = "pi_indexer_throws"
        };

        Assert.DoesNotThrowAsync(() => service.NewPayment(payment));
        var delivery = await db.PurchaseConfirmationDeliveries.SingleAsync();
        Assert.That(delivery.Recipient, Is.Null);
    }

    [Test]
    public async Task NewPayment_PrefersEventEmailOverIndexerLookup()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var userApi = new Mock<IUserApi>();
        var service = CreateService(db, userApi.Object);

        var payment = new PaymentEvent
        {
            UserId = "42",
            Email = "buyer@example.test",
            LegalLocale = "de",
            PaymentProvider = "stripe",
            PaymentProviderTransactionId = "pi_has_email"
        };

        await service.NewPayment(payment);

        userApi.Verify(
            api => api.UserEmailGetAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
        var delivery = await db.PurchaseConfirmationDeliveries.SingleAsync();
        Assert.That(delivery.Recipient, Is.EqualTo("buyer@example.test"));
        Assert.That(delivery.Locale, Is.EqualTo("de"));
    }

    [Test]
    public async Task NewPayment_FallsBackToIndexerWhenEventEmailIsBlank()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync("42", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleUser { Email = "indexer@example.test" });
        var service = CreateService(db, userApi.Object);

        var payment = new PaymentEvent
        {
            UserId = "42",
            PaymentProvider = "lemonsqueezy",
            PaymentProviderTransactionId = "pi_blank_email"
        };

        await service.NewPayment(payment);

        userApi.Verify(
            api => api.UserEmailGetAsync("42", It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
        var delivery = await db.PurchaseConfirmationDeliveries.SingleAsync();
        Assert.That(delivery.Recipient, Is.EqualTo("indexer@example.test"));
    }

    [Test]
    public async Task NewPayment_AcceptsNonNumericUserId()
    {
        // Regression test: UserId is Payments' opaque User.ExternalId with no numeric guarantee.
        // The old `!int.TryParse(payment.UserId, out _)` guard silently discarded every
        // confirmation for a non-numeric id.
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var userApi = new Mock<IUserApi>();
        var service = CreateService(db, userApi.Object);

        var payment = new PaymentEvent
        {
            UserId = "ordinary-user",
            Email = "buyer@example.test",
            PaymentProvider = "stripe",
            PaymentProviderTransactionId = "pi_non_numeric"
        };

        await service.NewPayment(payment);

        Assert.That(await db.PurchaseConfirmationDeliveries.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task DurableDeliveryFailureDoesNotPoisonDuplicateSuppression()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        await using var db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = CreateService(db, Mock.Of<IUserApi>());
        var message = CreateStoredMessage(storeIfOffline: true);
        message.Reference = "bazaar-retry-test";
        // The test service has no Redis connection: both attempts must reach delivery and fail,
        // rather than acknowledging the second attempt as an already-delivered notification.
        Assert.ThrowsAsync<NullReferenceException>(() => service.AddMessage(message, retryFailures: true));
        Assert.ThrowsAsync<NullReferenceException>(() => service.AddMessage(message, retryFailures: true));
    }

    [TestCase(HttpStatusCode.TooManyRequests, PushResult.TemporaryFailure)]
    [TestCase(HttpStatusCode.ServiceUnavailable, PushResult.TemporaryFailure)]
    [TestCase(HttpStatusCode.TemporaryRedirect, PushResult.TemporaryFailure)]
    [TestCase(HttpStatusCode.NotFound, PushResult.InvalidToken)]
    [TestCase(HttpStatusCode.NoContent, PushResult.Sent)]
    public async Task WebhookFailureDistinguishesRetryFromInvalidTarget(HttpStatusCode status, PushResult expected)
    {
        var clients = new StubWebhookClientFactory(request =>
        {
            Assert.That(request.Method, Is.EqualTo(System.Net.Http.HttpMethod.Post));
            Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://discord.com/api/v10/webhooks/123/test-token?thread_id=456&wait=true"));
            return status;
        });
        var service = CreateService(null, Mock.Of<IUserApi>(), clients);
        var delivery = await service.SendToTarget(new MessageContainer { Message = "Bazaar fill", Link = "http://example.test" },
            new NotificationTarget { Type = NotificationTarget.TargetType.DiscordWebhook, Target = "https://discordapp.com/api/v10/webhooks/123/test-token?thread_id=456" });
        Assert.That(delivery, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase("invalid")]
    [TestCase("http://discord.com/api/webhooks/123/test-token")]
    [TestCase("https://example.test/api/webhooks/123/test-token")]
    [TestCase("https://discord.com.example.test/api/webhooks/123/test-token")]
    [TestCase("https://user@discord.com/api/webhooks/123/test-token")]
    [TestCase("https://discord.com:8443/api/webhooks/123/test-token")]
    [TestCase("https://discord.com/api/webhooks/123/test-token#fragment")]
    [TestCase("https://discord.com/api/webhooks/123/test-token/other")]
    public async Task WebhookRejectsInvalidTargetsBeforeCreatingHttpClient(string address)
    {
        var clients = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        var service = CreateService(null, Mock.Of<IUserApi>(), clients.Object);

        var result = await service.SendToTarget(new MessageContainer(),
            new NotificationTarget { Type = NotificationTarget.TargetType.DiscordWebhook, Target = address });

        Assert.That(result, Is.EqualTo(PushResult.InvalidToken));
        clients.VerifyNoOtherCalls();
    }

    private static PaymentEvent ReminderEvent(string email = "buyer@example.test") => new()
    {
        UserId = "42",
        Email = email,
        PaymentProvider = "stripe",
        PaymentProviderTransactionId = "renewal-reminder:sub_1:20261201",
        ConfirmationType = "subscription_renewal_reminder",
        SubscriptionTermEndsAt = DateTime.UtcNow.AddDays(7)
    };

    [Test]
    public async Task NewPayment_RenewalReminder_IsQueuedOnceAsItsOwnReference()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        await using var db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = CreateService(db, Mock.Of<IUserApi>());
        var reminder = ReminderEvent();

        await service.NewPayment(reminder);
        await service.NewPayment(reminder);
        var purchase = ReminderEvent();
        purchase.ConfirmationType = null;
        await service.NewPayment(purchase);

        var references = await db.PurchaseConfirmationDeliveries.Select(row => row.Reference).ToListAsync();
        Assert.That(references, Has.Count.EqualTo(2));
        Assert.That(references, Does.Contain(MessageService.PurchaseConfirmationReference(
            "stripe", reminder.PaymentProviderTransactionId, "subscription_renewal_reminder")));
    }

    [Test]
    public async Task NewPayment_RenewalReminderWithoutEmail_ResolvesViaIndexerAndIsQueued()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        await using var db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleUser { Email = "found@example.test" });
        var service = CreateService(db, userApi.Object);

        await service.NewPayment(ReminderEvent(email: null));

        var row = await db.PurchaseConfirmationDeliveries.SingleAsync();
        Assert.That(row.Recipient, Is.EqualTo("found@example.test"));
    }

    [Test]
    public async Task NewPayment_RenewalReminderWithoutAnyEmail_IsStillQueuedForLaterResolution()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        await using var db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GoogleUser)null);
        var service = CreateService(db, userApi.Object);

        await service.NewPayment(ReminderEvent(email: " "));

        var row = await db.PurchaseConfirmationDeliveries.SingleAsync();
        Assert.That(row.Recipient, Is.Null);
    }

    private static MessageService CreateService(EventDbContext db, IUserApi userApi, IHttpClientFactory clients = null)
    {
        // GetCurrentValue<AccountInfo> only needs a working ISettingsApi that resolves quickly;
        // NoContent makes it return the default (null) without any retry delay.
        var settingsApi = new Mock<ISettingsApi>();
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(
                HttpStatusCode.NoContent, (string)null));
        var settingsService = new SettingsService(
            new ConfigurationBuilder().Build(),
            NullLogger<SettingsService>.Instance,
            settingsApi.Object);

        // NewPayment only touches db, userApi, settingsService and the logger; the remaining
        // dependencies are safe to leave null for these tests.
        return new MessageService(
            db,
            connection: null,
            productsApi: null,
            logger: NullLogger<MessageService>.Instance,
            lockService: null,
            settingsService: settingsService,
            config: null,
            premiumService: null,
            doubleNotificationPreventer: new DoubleNotificationPreventer(),
            pushService: null,
            userApi: userApi,
            httpClients: clients);
    }

    private static MessageContainer CreateStoredMessage(bool storeIfOffline)
    {
        return new MessageContainer
        {
            Message = "cleanup test",
            Reference = Guid.NewGuid().ToString("N")[..32],
            Setings = new Models.Settings { StoreIfOffline = storeIfOffline },
            User = new Models.User { UserId = Guid.NewGuid().ToString("N") }
        };
    }
}

internal sealed class StubWebhookClientFactory(Func<HttpRequestMessage, HttpStatusCode> respond) : IHttpClientFactory
{
    public HttpClient CreateClient(string name)
    {
        Assert.That(name, Is.EqualTo(MessageService.DiscordWebhookClient));
        return new HttpClient(new StubWebhookHandler(respond));
    }

    private sealed class StubWebhookHandler(Func<HttpRequestMessage, HttpStatusCode> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(respond(request)));
    }
}
