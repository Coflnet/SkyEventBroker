using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.EventBroker.Models;
using Coflnet.Sky.Indexer.Client.Api;
using Coflnet.Sky.Indexer.Client.Client;
using Coflnet.Sky.Indexer.Client.Model;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.EventBroker.Services;

public class PurchaseConfirmationDeliveryServiceTests
{
    [Test]
    public async Task ProcessOne_RetriesFailureThenKeepsSingleSentReceipt()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var payment = new PaymentEvent
        {
            UserId = "42",
            ProductId = "7",
            PaymentProvider = "stripe",
            PaymentProviderTransactionId = "pi_123",
            Timestamp = DateTime.UtcNow
        };
        db.PurchaseConfirmationDeliveries.Add(
            new PurchaseConfirmationDelivery
            {
                Reference = "mail0123456789ABCDEF01234567",
                Recipient = "buyer@example.test",
                Locale = "en-US",
                Payload = JsonConvert.SerializeObject(payment),
                CreatedAt = DateTime.UtcNow,
                NextAttemptAt = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var sender = new RecordingSender { FailNext = true };
        var service = new PurchaseConfirmationDeliveryService(
            db,
            sender,
            Mock.Of<IUserApi>(),
            NullLogger<PurchaseConfirmationDeliveryService>.Instance);

        const string sentName = "sky_eventbroker_purchase_confirmation_sent_total";
        var before = Value(await MetricsText(), sentName);
        Assert.That(await service.ProcessOneAsync(), Is.True);
        db.ChangeTracker.Clear();
        var failed = await db.PurchaseConfirmationDeliveries.SingleAsync();
        Assert.That(failed.SentAt, Is.Null);
        Assert.That(failed.Attempts, Is.EqualTo(1));
        Assert.That(failed.LastError, Is.EqualTo("[other] InvalidOperationException: temporary SMTP failure"));

        failed.NextAttemptAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        Assert.That(await service.ProcessOneAsync(), Is.True);
        Assert.That(await service.ProcessOneAsync(), Is.False);

        db.ChangeTracker.Clear();
        var sent = await db.PurchaseConfirmationDeliveries
            .AsNoTracking()
            .SingleAsync();
        Assert.That(sender.Deliveries, Has.Count.EqualTo(1));
        Assert.That(Value(await MetricsText(), sentName), Is.EqualTo(before + 1));
        Assert.That(sent.SentAt, Is.Not.Null);
        Assert.That(sent.LastError, Is.Null);
        Assert.That(sent.Attempts, Is.EqualTo(2));
        Assert.That(sent.Recipient, Is.Null);
        Assert.That(sent.Payload, Is.Null);
    }

    [Test]
    public async Task ProcessOne_SlowFailureSchedulesRetryStrictlyInTheFuture()
    {
        // Regression test: retryAt used to be computed from "now" captured before the send, so a
        // slow failure (SmtpClient's ~100s default timeout) could push retryAt into the past,
        // making the backoff a no-op.
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var payment = new PaymentEvent
        {
            UserId = "42",
            ProductId = "7",
            PaymentProvider = "stripe",
            PaymentProviderTransactionId = "pi_slow",
            Timestamp = DateTime.UtcNow
        };
        db.PurchaseConfirmationDeliveries.Add(
            new PurchaseConfirmationDelivery
            {
                Reference = "mailSLOW00000000000000000001",
                Recipient = "buyer@example.test",
                Locale = "en-US",
                Payload = JsonConvert.SerializeObject(payment),
                CreatedAt = DateTime.UtcNow,
                NextAttemptAt = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var sender = new RecordingSender
        {
            FailNext = true,
            DelayBeforeFail = TimeSpan.FromMilliseconds(50)
        };
        var service = new PurchaseConfirmationDeliveryService(
            db,
            sender,
            Mock.Of<IUserApi>(),
            NullLogger<PurchaseConfirmationDeliveryService>.Instance);

        Assert.That(await service.ProcessOneAsync(), Is.True);

        db.ChangeTracker.Clear();
        var failed = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(failed.NextAttemptAt, Is.GreaterThan(DateTime.UtcNow));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ProcessOne_Plain550RetriesFastThenEvery30MinutesUntil48Hours(bool reminder)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection, reminder ? DateTime.UtcNow.AddDays(7) : null);
        await using var _ = db;
        sender.Failure = new SmtpException(SmtpStatusCode.MailboxUnavailable, "sender denied");
        var deliveries = db.PurchaseConfirmationDeliveries;

        var kind = reminder ? "renewal_reminder" : "purchase_confirmation";
        var prefix = $"sky_eventbroker_{kind}_";
        const string label = "{reason=\"smtp_error\"}";
        var before = await MetricsText();
        for (var attempt = 1; attempt <= 11; attempt++)
        {
            await deliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
            var start = DateTime.UtcNow;
            Assert.That(await service.ProcessOneAsync(), Is.True);
            var row = await deliveries.AsNoTracking().SingleAsync();
            var seconds = attempt >= 10 ? 1800 : 1 << Math.Min(attempt, 8);
            Assert.That(row.Attempts, Is.EqualTo(attempt));
            Assert.That(row.FailedAt, Is.Null);
            Assert.That(row.LastError, Does.StartWith("[smtp_error] SmtpException: "));
            Assert.That(row.NextAttemptAt, Is.InRange(start.AddSeconds(seconds), DateTime.UtcNow.AddSeconds(seconds)));
        }

        var waiting = await MetricsText();
        var failedName = prefix + "attempt_failed_total" + label;
        var parkedName = prefix + "parked_total" + label;
        Assert.That(Value(waiting, failedName), Is.EqualTo(Value(before, failedName) + 11));
        Assert.That(Value(waiting, parkedName), Is.EqualTo(Value(before, parkedName)));

        await deliveries.ExecuteUpdateAsync(u => u
            .SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddHours(-48))
            .SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
        Assert.That(await service.ProcessOneAsync(), Is.True);
        var parked = await deliveries.AsNoTracking().SingleAsync();
        Assert.That(parked.FailedAt, Is.Not.Null);
        Assert.That(parked.SentAt, Is.Null);
        Assert.That(parked.LeaseId, Is.Null);
        Assert.That(parked.LeaseUntil, Is.Null);
        Assert.That(Value(await MetricsText(), parkedName), Is.EqualTo(Value(before, parkedName) + 1));
        Assert.That(await service.ProcessOneAsync(), Is.False);
    }

    [TestCase(47, false)]
    [TestCase(48, true)]
    public async Task ProcessOne_TransientExpiryUsesRowAgeEvenOnFirstAttempt(int hours, bool shouldPark)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection);
        await using var _ = db;
        sender.Failure = new SmtpException("down");
        await db.PurchaseConfirmationDeliveries.ExecuteUpdateAsync(u =>
            u.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddHours(-hours)));

        await service.ProcessOneAsync();

        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.FailedAt.HasValue, Is.EqualTo(shouldPark));
    }

    [TestCase("agreement_mismatch")]
    [TestCase("terms_mismatch")]
    [TestCase("withdrawal_mismatch")]
    public async Task ProcessOne_ManifestSkewGetsAFullSlowRetryEvenOnOldRows(string reason)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection);
        await using var _ = db;
        sender.Failure = new PurchaseConfirmationException(reason, "mismatch");
        var deliveries = db.PurchaseConfirmationDeliveries;

        await deliveries.ExecuteUpdateAsync(u => u
            .SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-3))
            .SetProperty(r => r.Attempts, 8));
        await service.ProcessOneAsync();
        var first = await deliveries.AsNoTracking().SingleAsync();
        Assert.That(first.FailedAt, Is.Null);
        Assert.That(first.LastError, Does.StartWith($"[{reason}] "));

        // Attempt ten is interrupted by shutdown. Even an expired lease is no evidence
        // that 30 minutes have passed since the first mismatch.
        using var shutdown = new CancellationTokenSource();
        sender.OnSend = shutdown.Cancel;
        await deliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
        Assert.CatchAsync<OperationCanceledException>(() => service.ProcessOneAsync(shutdown.Token));
        sender.OnSend = null;
        await deliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.LeaseUntil, DateTime.UtcNow.AddSeconds(-1)));
        await service.ProcessOneAsync();
        var waiting = await deliveries.AsNoTracking().SingleAsync();
        Assert.That(waiting.FailedAt, Is.Null);
        Assert.That(waiting.Attempts, Is.EqualTo(10));
        Assert.That(waiting.LastError, Is.EqualTo(first.LastError));
        Assert.That(waiting.NextAttemptAt, Is.EqualTo(DateTime.UtcNow.AddMinutes(30)).Within(TimeSpan.FromSeconds(2)));
    }

    [TestCase(29, 15, false)]
    [TestCase(30, 1, true)]
    public async Task ProcessOne_MismatchWindowUsesElapsedTimeAcrossDocuments(int minutes, int attempts, bool park)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection);
        await using var _ = db;
        var deliveries = db.PurchaseConfirmationDeliveries;
        var since = DateTime.UtcNow.AddMinutes(-minutes);
        await deliveries.ExecuteUpdateAsync(u => u
            .SetProperty(r => r.CreatedAt, since.AddDays(-1))
            .SetProperty(r => r.Attempts, attempts)
            .SetProperty(r => r.LastError, $"[agreement_mismatch] mismatchSince={since:O} mismatch"));
        sender.Failure = new PurchaseConfirmationException("withdrawal_mismatch", "mismatch");

        await service.ProcessOneAsync();

        var row = await deliveries.AsNoTracking().SingleAsync();
        Assert.That(row.FailedAt.HasValue, Is.EqualTo(park));
        if (!park)
            Assert.That(row.NextAttemptAt, Is.EqualTo(since.AddMinutes(30)));
    }

    [Test]
    public async Task ProcessOne_AmbiguousSmtpTimeoutParksOnTenthAttempt()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection);
        await using var _ = db;
        sender.Failure = new PurchaseConfirmationException("smtp_timeout", "send timed out");
        var deliveries = db.PurchaseConfirmationDeliveries;
        await deliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.Attempts, 8));

        await service.ProcessOneAsync();
        Assert.That((await deliveries.AsNoTracking().SingleAsync()).FailedAt, Is.Null);
        await deliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
        await service.ProcessOneAsync();

        var row = await deliveries.AsNoTracking().SingleAsync();
        Assert.That(row.FailedAt, Is.Not.Null);
        Assert.That(row.LastError, Does.StartWith("[smtp_timeout] "));
        Assert.That(await service.ProcessOneAsync(), Is.False);
    }

    [Test]
    public async Task Metrics_RefreshReadsExistingOutboxAndClearsWhenEmpty()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, _) = await DeliverySetup(connection);
        await using var context = db;
        var now = DateTime.UtcNow;
        var deliveries = db.PurchaseConfirmationDeliveries;
        deliveries.AddRange(
            new() { Reference = "sent", CreatedAt = now.AddDays(-3), SentAt = now },
            new() { Reference = "parked", CreatedAt = now.AddHours(-2), FailedAt = now });
        await db.SaveChangesAsync();

        const string age = "sky_eventbroker_purchase_confirmation_oldest_unsent_age_seconds";
        const string parked = "sky_eventbroker_purchase_confirmation_parked_rows";
        await service.RefreshMetricsAsync(CancellationToken.None);
        var metrics = await MetricsText();
        Assert.That(Value(metrics, parked), Is.EqualTo(1));
        Assert.That(Value(metrics, age), Is.EqualTo(7200).Within(2));

        await deliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.FailedAt, (DateTime?)null));
        await service.RefreshMetricsAsync(CancellationToken.None);
        metrics = await MetricsText();
        Assert.That(Value(metrics, parked), Is.Zero);
        Assert.That(Value(metrics, age), Is.EqualTo(7200).Within(2));

        await deliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.SentAt, now));
        await service.RefreshMetricsAsync(CancellationToken.None);
        Assert.That(Value(await MetricsText(), age), Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ProcessOne_PermanentRecipientRejectionParksOnceAndCountsByReason(bool reminder)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection, reminder ? DateTime.UtcNow.AddDays(7) : null);
        await using var _ = db;
        sender.Failure = new SmtpFailedRecipientException(
            SmtpStatusCode.MailboxUnavailable, "buyer@example.test", "5.1.1 Unknown mailbox");
        var before = await MetricsText();
        await service.ProcessOneAsync();

        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.Attempts, Is.EqualTo(1));
        Assert.That(row.FailedAt, Is.Not.Null);
        Assert.That(row.LastError, Does.StartWith("[smtp_rejected_recipient] "));
        Assert.That(await service.ProcessOneAsync(), Is.False);
        var after = await MetricsText();
        var kind = reminder ? "renewal_reminder" : "purchase_confirmation";
        foreach (var counter in new[] { "parked", "attempt_failed" })
        {
            var name = $"sky_eventbroker_{kind}_{counter}_total{{reason=\"smtp_rejected_recipient\"}}";
            Assert.That(Value(after, name), Is.EqualTo(Value(before, name) + 1));
        }
    }

    [Test]
    public async Task ProcessOne_LeaseCoversIndexerArchiveAndSmtpTimeouts()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection);
        await using var _ = db;
        DateTime? leaseUntil = null;
        sender.OnSend = () => leaseUntil = db.PurchaseConfirmationDeliveries.AsNoTracking().Single().LeaseUntil;
        var budget = TimeSpan.FromSeconds(100 + 30) + PurchaseConfirmationEmailService.DefaultSendTimeout;
        var start = DateTime.UtcNow;

        await service.ProcessOneAsync();

        Assert.That(leaseUntil, Is.GreaterThan(start + budget));
    }

    [Test]
    public async Task ProcessOne_ShutdownDuringSendDoesNotCountAsSmtpFailure()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection);
        await using var _ = db;
        using var shutdown = new CancellationTokenSource();
        sender.OnSend = shutdown.Cancel;
        sender.Failure = new OperationCanceledException(shutdown.Token);
        const string metric = "sky_eventbroker_purchase_confirmation_attempt_failed_total{reason=\"smtp_error\"}";
        var before = Value(await MetricsText(), metric);

        Assert.CatchAsync<OperationCanceledException>(() => service.ProcessOneAsync(shutdown.Token));

        Assert.That(Value(await MetricsText(), metric), Is.EqualTo(before));
        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.LastError, Is.Null);
        Assert.That(row.Attempts, Is.Zero);
    }

    [Test]
    public async Task Metrics_InstantiatingServiceExportsEachReasonAndSentCounterOnce()
    {
        _ = new PurchaseConfirmationDeliveryService(null, null, null, null);
        var metrics = await MetricsText();
        foreach (var kind in new[] { "purchase_confirmation", "renewal_reminder" })
        {
            var prefix = $"sky_eventbroker_{kind}_";
            Assert.That(Value(metrics, prefix + "sent_total"), Is.GreaterThanOrEqualTo(0));
            Assert.That(metrics.Any(line => line.StartsWith(prefix + "parked_total ", StringComparison.Ordinal)), Is.False);
            foreach (var reason in PurchaseConfirmationFailure.Reasons)
            {
                Assert.That(Value(metrics, $"{prefix}parked_total{{reason=\"{reason}\"}}"), Is.GreaterThanOrEqualTo(0));
                Assert.That(Value(metrics, $"{prefix}attempt_failed_total{{reason=\"{reason}\"}}"), Is.GreaterThanOrEqualTo(0));
            }
        }
    }

    private static async Task<string[]> MetricsText()
    {
        using var buffer = new MemoryStream();
        await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(buffer);
        return Encoding.UTF8.GetString(buffer.ToArray()).Split('\n');
    }

    private static double Value(string[] metrics, string name)
    {
        var line = metrics.Single(item => item.StartsWith(name + " ", StringComparison.Ordinal));
        return double.Parse(line[(name.Length + 1)..], CultureInfo.InvariantCulture);
    }

    [TestCase(550, "5.7.1 Relaying denied")]
    [TestCase(553, "Sender rejected")]
    [TestCase(550, "Mailbox unavailable")]
    [TestCase(550, "5.2.2 Quota exceeded")]
    [TestCase(550, "5.1.11 Other address status")]
    [TestCase(550, "5.1.0 Sender address rejected")]
    [TestCase(550, "Relay denied, see 5.1.1 for information")]
    [TestCase(550, "5.7.1 Policy denied, see 5.1.1")]
    public void Classify_RelayRejectionsAreTransient(int status, string reply)
    {
        var failure = new SmtpFailedRecipientException((SmtpStatusCode)status, "a@b.test", reply);
        Assert.That(PurchaseConfirmationFailure.Classify(failure),
            Is.EqualTo(("smtp_error", PurchaseConfirmationFailureKind.Transient)));
    }

    [TestCase("5.1.1")]
    [TestCase("5.1.10")]
    [TestCase("5.2.1")]
    public void Classify_BadMailboxIsPermanent(string code)
    {
        var failure = new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "a@b.test", code + " Rejected");
        Assert.That(PurchaseConfirmationFailure.Classify(failure),
            Is.EqualTo(("smtp_rejected_recipient", PurchaseConfirmationFailureKind.Permanent)));
    }

    private static IEnumerable<TestCaseData> ClassifierCases()
    {
        yield return new(new SmtpFailedRecipientException(SmtpStatusCode.MailboxBusy, "a@b.test"), "smtp_error");
        yield return new(new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, ""), "smtp_error");
        yield return new(new SmtpFailedRecipientException(SmtpStatusCode.TransactionFailed, "a@b.test"), "smtp_error");
        yield return new(new SmtpException(SmtpStatusCode.MailboxUnavailable), "smtp_error");
        yield return new(new SmtpException("send failed", new TimeoutException()), "smtp_timeout");
        yield return new(new SmtpException("send failed", new IOException("read", new SocketException((int)SocketError.TimedOut))), "smtp_timeout");
        yield return new(new SocketException(), "smtp_error");
        yield return new(new TaskCanceledException(), "smtp_error");
        yield return new(new TimeoutException(), "smtp_error");
        yield return new(new IOException(), "smtp_error");
        yield return new(new ApiException(404, "missing"), "no_recipient");
        yield return new(new ApiException(500, "down"), "recipient_lookup_failed");
        yield return new(new System.Net.Http.HttpRequestException(), "recipient_lookup_failed");
        yield return new(new DbUpdateException("db"), "database");
        yield return new(new Exception("outer", new SqliteException("down", 1)), "database");
        yield return new(new PurchaseConfirmationException("recipient_lookup_failed", "down", new TimeoutException()),
            "recipient_lookup_failed");
        yield return new(new PurchaseConfirmationException("unexpected", "x"), "other");
        yield return new(new InvalidOperationException("unknown"), "other");
    }

    [TestCaseSource(nameof(ClassifierCases))]
    public void Classify_TransientFailuresUseFixedReasons(Exception exception, string reason)
    {
        Assert.That(PurchaseConfirmationFailure.Classify(exception),
            Is.EqualTo((reason, PurchaseConfirmationFailureKind.Transient)));
    }

    [Test]
    public void LastError_BoundsTextAndParsesOnlyKnownReasons()
    {
        var error = PurchaseConfirmationFailure.FormatError("smtp_error", new SmtpException(new string('x', 2100)));
        Assert.That(error, Has.Length.EqualTo(2000));
        Assert.That(PurchaseConfirmationFailure.ParseReason(error), Is.EqualTo("smtp_error"));
        Assert.That(PurchaseConfirmationFailure.ParseReason("[unexpected] x"), Is.Null);
        Assert.That(PurchaseConfirmationFailure.ParseReason("[malformed"), Is.Null);
    }

    [TestCase(null)]
    [TestCase("null")]
    [TestCase("{")]
    public async Task ProcessOne_InvalidPayloadNeedsOperatorReview(string payload)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection);
        await using var _ = db;
        await db.PurchaseConfirmationDeliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.Payload, payload));

        await service.ProcessOneAsync();

        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.FailedAt, Is.Not.Null);
        Assert.That(row.LastError, Does.StartWith("[invalid_payload] "));
        Assert.That(sender.Deliveries, Is.Empty);
    }

    [Test]
    public async Task ProcessOne_RowHasNoRecipient_ResolvesViaIndexerAndSendsToIt()
    {
        // NewPayment now enqueues rows with a null Recipient whenever the indexer lookup could
        // not be resolved inline, so delivery is never gated on the email address at enqueue
        // time. This is that address being resolved later, once the indexer actually has it.
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var payment = new PaymentEvent
        {
            UserId = "42",
            ProductId = "7",
            PaymentProvider = "stripe",
            PaymentProviderTransactionId = "pi_resolve_later",
            Timestamp = DateTime.UtcNow
        };
        db.PurchaseConfirmationDeliveries.Add(
            new PurchaseConfirmationDelivery
            {
                Reference = "mailRESOLVE000000000000000001",
                Recipient = null,
                Locale = "en-US",
                Payload = JsonConvert.SerializeObject(payment),
                CreatedAt = DateTime.UtcNow,
                NextAttemptAt = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync("42", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleUser { Email = "resolved@example.test" });
        var sender = new RecordingSender();
        var service = new PurchaseConfirmationDeliveryService(
            db,
            sender,
            userApi.Object,
            NullLogger<PurchaseConfirmationDeliveryService>.Instance);

        Assert.That(await service.ProcessOneAsync(), Is.True);

        Assert.That(sender.Recipients, Is.EqualTo(new[] { "resolved@example.test" }));
        db.ChangeTracker.Clear();
        var sent = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(sent.SentAt, Is.Not.Null);
    }

    [TestCase(404, "no_recipient")]
    [TestCase(503, "recipient_lookup_failed")]
    public async Task ProcessOne_IndexerErrorsRetryWithReason(int status, string reason)
    {
        // Mirrors the production failure: the indexer throws ApiException("user_not_found") for
        // an account with no email on file. Nothing must be sent, and this is a transient/data
        // condition like any other send failure - it goes through the normal backoff, not an
        // immediate park.
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<EventDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new EventDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var payment = new PaymentEvent
        {
            UserId = "42",
            ProductId = "7",
            PaymentProvider = "stripe",
            PaymentProviderTransactionId = "pi_still_no_email",
            Timestamp = DateTime.UtcNow
        };
        db.PurchaseConfirmationDeliveries.Add(
            new PurchaseConfirmationDelivery
            {
                Reference = "mailSTILLNONE00000000000001",
                Recipient = null,
                Locale = "en-US",
                Payload = JsonConvert.SerializeObject(payment),
                CreatedAt = DateTime.UtcNow,
                NextAttemptAt = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync("42", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException(status, "Error calling UserEmailGet"));
        var sender = new RecordingSender();
        var service = new PurchaseConfirmationDeliveryService(
            db,
            sender,
            userApi.Object,
            NullLogger<PurchaseConfirmationDeliveryService>.Instance);

        Assert.That(await service.ProcessOneAsync(), Is.True);

        Assert.That(sender.Recipients, Is.Empty);
        db.ChangeTracker.Clear();
        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.SentAt, Is.Null);
        Assert.That(row.FailedAt, Is.Null);
        Assert.That(row.Attempts, Is.EqualTo(1));
        Assert.That(row.LastError, Does.StartWith($"[{reason}] "));
        Assert.That(row.NextAttemptAt, Is.GreaterThan(DateTime.UtcNow));
    }

    private static async Task<(PurchaseConfirmationDeliveryService Service, EventDbContext Db, RecordingSender Sender)> DeliverySetup(
        SqliteConnection connection, DateTime? termEndsAt = null)
    {
        var db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var payment = new PaymentEvent
        {
            UserId = "42",
            PaymentProvider = "stripe",
            PaymentProviderTransactionId = "renewal-reminder:sub_1:20261201",
            ConfirmationType = termEndsAt.HasValue ? "subscription_renewal_reminder" : null,
            SubscriptionTermEndsAt = termEndsAt
        };
        db.PurchaseConfirmationDeliveries.Add(new PurchaseConfirmationDelivery
        {
            Reference = "mail0123456789ABCDEF01234567",
            Recipient = "buyer@example.test",
            Locale = "de",
            Payload = JsonConvert.SerializeObject(payment),
            CreatedAt = DateTime.UtcNow,
            NextAttemptAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var sender = new RecordingSender();
        var service = new PurchaseConfirmationDeliveryService(db, sender, Mock.Of<IUserApi>(), NullLogger<PurchaseConfirmationDeliveryService>.Instance);
        return (service, db, sender);
    }

    [Test]
    public async Task ProcessOne_RenewalReminderIsSentOnceAndNotAgain()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection, DateTime.UtcNow.AddDays(7));
        await using var _ = db;

        Assert.That(await service.ProcessOneAsync(), Is.True);
        Assert.That(await service.ProcessOneAsync(), Is.False);

        Assert.That(sender.Recipients, Is.EqualTo(new[] { "buyer@example.test" }));
        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.SentAt, Is.Not.Null);
        Assert.That(row.Payload, Is.Null);
    }

    [Test]
    public async Task ProcessOne_RenewalReminderWhoseTermEndedIsSkippedNotSent()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection, DateTime.UtcNow.AddMinutes(-1));
        await using var _ = db;

        Assert.That(await service.ProcessOneAsync(), Is.True);

        Assert.That(sender.Recipients, Is.Empty);
        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.SentAt, Is.Not.Null);
        Assert.That(row.LastError, Does.StartWith("skipped"));
        Assert.That(await service.ProcessOneAsync(), Is.False);
    }

    [Test]
    public async Task ProcessOne_RenewalReminderWithoutRecipientResolvesViaIndexerAtSendTime()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (_, db, sender) = await DeliverySetup(connection, DateTime.UtcNow.AddDays(7));
        await using var _db = db;
        await db.PurchaseConfirmationDeliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.Recipient, (string)null));
        var userApi = new Mock<IUserApi>();
        userApi.Setup(api => api.UserEmailGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleUser { Email = "late@example.test" });
        var service = new PurchaseConfirmationDeliveryService(db, sender, userApi.Object, NullLogger<PurchaseConfirmationDeliveryService>.Instance);

        Assert.That(await service.ProcessOneAsync(), Is.True);

        Assert.That(sender.Recipients, Is.EqualTo(new[] { "late@example.test" }));
    }

    [Test]
    public async Task ProcessOne_RenewalReminderWithoutAnyRecipientIsRetriedNotLost()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var (service, db, sender) = await DeliverySetup(connection, DateTime.UtcNow.AddDays(7));
        await using var _db = db;
        await db.PurchaseConfirmationDeliveries.ExecuteUpdateAsync(u => u.SetProperty(r => r.Recipient, (string)null));

        Assert.That(await service.ProcessOneAsync(), Is.True);

        Assert.That(sender.Recipients, Is.Empty);
        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.SentAt, Is.Null);
        Assert.That(row.FailedAt, Is.Null);
        Assert.That(row.LastError, Does.StartWith("[no_recipient] "));
        Assert.That(row.NextAttemptAt, Is.GreaterThan(DateTime.UtcNow));
    }

    [Test]
    public void PurchaseReference_NormalizesProviderAndType()
    {
        Assert.That(
            MessageService.PurchaseConfirmationReference(
                " Stripe ",
                " pi_123 ",
                " TRIAL "),
            Is.EqualTo(
                MessageService.PurchaseConfirmationReference(
                    "stripe",
                    "pi_123",
                    "trial")));
    }

    private sealed class RecordingSender : IPurchaseConfirmationEmailSender
    {
        public Action OnSend { get; set; }
        public bool FailNext { get; set; }
        public Exception Failure { get; set; }
        public TimeSpan? DelayBeforeFail { get; set; }
        public List<string> Deliveries { get; } = [];
        public List<string> Recipients { get; } = [];

        public async Task SendAsync(
            string toEmail,
            string locale,
            PaymentEvent payment,
            string confirmationReference = null,
            System.Threading.CancellationToken cancellationToken = default)
        {
            OnSend?.Invoke();
            if (DelayBeforeFail.HasValue)
                await Task.Delay(DelayBeforeFail.Value);
            if (Failure != null)
                throw Failure;
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("temporary SMTP failure");
            }

            Deliveries.Add(confirmationReference);
            Recipients.Add(toEmail);
        }
    }
}
