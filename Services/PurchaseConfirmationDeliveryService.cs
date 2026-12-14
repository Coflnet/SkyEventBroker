using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.EventBroker.Models;
using Coflnet.Sky.Indexer.Client.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Prometheus;

namespace Coflnet.Sky.EventBroker.Services;

public sealed class PurchaseConfirmationDeliveryService
{
    private static readonly Gauge oldestUnsentAge = Metrics.CreateGauge(
        "sky_eventbroker_purchase_confirmation_oldest_unsent_age_seconds",
        "Age of the oldest unsent confirmation or reminder, including parked rows");
    private static readonly Gauge parkedRows = Metrics.CreateGauge(
        "sky_eventbroker_purchase_confirmation_parked_rows",
        "Unsent confirmations and reminders currently parked for operator review");
    private static readonly Counter parkedCount = FailureCounter(
        "sky_eventbroker_purchase_confirmation_parked_total",
        "Purchase confirmations parked for operator review");
    private static readonly Counter attemptFailedCount = FailureCounter(
        "sky_eventbroker_purchase_confirmation_attempt_failed_total",
        "Failed purchase confirmation delivery attempts");
    private static readonly Counter sentCount = Metrics.CreateCounter(
        "sky_eventbroker_purchase_confirmation_sent_total",
        "Purchase confirmation emails successfully sent");
    private static readonly Counter reminderSentCount = Metrics.CreateCounter(
        "sky_eventbroker_renewal_reminder_sent_total",
        "Subscription renewal reminder emails successfully sent");
    private static readonly Counter reminderParkedCount = FailureCounter(
        "sky_eventbroker_renewal_reminder_parked_total",
        "Renewal reminders parked for operator review");
    private static readonly Counter reminderAttemptFailedCount = FailureCounter(
        "sky_eventbroker_renewal_reminder_attempt_failed_total",
        "Failed renewal reminder delivery attempts");
    private static readonly Counter reminderSkippedCount = Metrics.CreateCounter(
        "sky_eventbroker_renewal_reminder_skipped_total",
        "Subscription renewal reminders not sent because the term had already ended");
    // Leave room for the indexer, an archive download, SMTP and the mark-as-sent retries.
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);

    private const int MaxFastAttempts = 10;
    private static readonly TimeSpan SlowRetryInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxRowAge = TimeSpan.FromHours(48);

    // Export idle reasons too. The gauges cover rows that predate the first scrape.
    static PurchaseConfirmationDeliveryService()
    {
        foreach (var reason in PurchaseConfirmationFailure.Reasons)
        {
            parkedCount.WithLabels(reason);
            attemptFailedCount.WithLabels(reason);
            reminderParkedCount.WithLabels(reason);
            reminderAttemptFailedCount.WithLabels(reason);
        }
    }

    private static Counter FailureCounter(string name, string help) =>
        Metrics.CreateCounter(name, help, new CounterConfiguration { LabelNames = ["reason"] });

    /// <summary>
    /// How many times the mark-as-sent update is retried after a successful send before giving up
    /// and leaving the lease to expire, so a transient write failure does not cause a resend.
    /// </summary>
    private const int MarkSentAttempts = 3;

    private readonly EventDbContext db;
    private readonly IPurchaseConfirmationEmailSender emailService;
    private readonly Coflnet.Sky.Indexer.Client.Api.IUserApi userApi;
    private readonly ILogger<PurchaseConfirmationDeliveryService> logger;

    public PurchaseConfirmationDeliveryService(
        EventDbContext db,
        IPurchaseConfirmationEmailSender emailService,
        Coflnet.Sky.Indexer.Client.Api.IUserApi userApi,
        ILogger<PurchaseConfirmationDeliveryService> logger)
    {
        this.db = db;
        this.emailService = emailService;
        this.userApi = userApi;
        this.logger = logger;
    }

    internal async Task RefreshMetricsAsync(CancellationToken cancellationToken)
    {
        var backlog = await db.PurchaseConfirmationDeliveries
            .Where(row => row.SentAt == null)
            .GroupBy(row => row.SentAt)
            .Select(rows => new
            {
                Oldest = rows.Min(row => row.CreatedAt),
                Parked = rows.Count(row => row.FailedAt != null)
            })
            .SingleOrDefaultAsync(cancellationToken);
        parkedRows.Set(backlog?.Parked ?? 0);
        oldestUnsentAge.Set(backlog == null ? 0 : Math.Max(0, (DateTime.UtcNow - backlog.Oldest).TotalSeconds));
    }

    internal async Task<bool> ProcessOneAsync(
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var candidateId = await db.PurchaseConfirmationDeliveries
            .AsNoTracking()
            .Where(row => row.SentAt == null
                && row.FailedAt == null
                && row.NextAttemptAt <= now
                && (row.LeaseUntil == null || row.LeaseUntil <= now))
            .OrderBy(row => row.CreatedAt)
            .Select(row => (long?)row.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (!candidateId.HasValue)
            return false;

        var leaseId = Guid.NewGuid();
        var claimed = await db.PurchaseConfirmationDeliveries
            .Where(row => row.Id == candidateId.Value
                && row.SentAt == null
                && row.FailedAt == null
                && row.NextAttemptAt <= now
                && (row.LeaseUntil == null || row.LeaseUntil <= now))
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.LeaseId, leaseId)
                .SetProperty(row => row.LeaseUntil, now + LeaseDuration),
                cancellationToken);
        if (claimed == 0)
            return true;

        var isReminder = false;
        var row = await db.PurchaseConfirmationDeliveries
            .AsNoTracking()
            .SingleAsync(item => item.Id == candidateId.Value
                && item.LeaseId == leaseId, cancellationToken);
        // Persist the attempt only with its outcome. Shutdown can interrupt a claim.
        row.Attempts++;
        try
        {
            var payment = ReadPayment(row.Payload);
            isReminder = PurchaseConfirmationEmailService.IsRenewalReminder(payment);
            if (IsOutdatedReminder(payment))
            {
                await MarkSkippedAsync(row, leaseId, cancellationToken);
                return true;
            }
            var recipient = await ResolveRecipientAsync(row, payment, isReminder, cancellationToken);
            await emailService.SendAsync(
                recipient,
                row.Locale,
                payment,
                row.Reference,
                cancellationToken);
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RecordFailureAsync(row, isReminder, exception, cancellationToken);
            return true;
        }

        // SMTP accepted the message. Retry only the database write from here.
        (isReminder ? reminderSentCount : sentCount).Inc();
        logger.LogInformation(
            "Sent {Kind} {Reference} on attempt {Attempts}",
            Kind(isReminder),
            row.Reference,
            row.Attempts);
        await MarkSentAsync(row, isReminder);
        return true;
    }

    private async Task MarkSentAsync(PurchaseConfirmationDelivery row, bool isReminder)
    {
        var sentAt = DateTime.UtcNow;
        for (var attempt = 1; attempt <= MarkSentAttempts; attempt++)
        {
            try
            {
                var updated = await db.PurchaseConfirmationDeliveries
                    .Where(item => item.Id == row.Id && item.LeaseId == row.LeaseId)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(item => item.Attempts, row.Attempts)
                        .SetProperty(item => item.SentAt, sentAt)
                        .SetProperty(item => item.Recipient, (string)null)
                        .SetProperty(item => item.Locale, (string)null)
                        .SetProperty(item => item.Payload, (string)null)
                        .SetProperty(item => item.LeaseId, (Guid?)null)
                        .SetProperty(item => item.LeaseUntil, (DateTime?)null)
                        .SetProperty(item => item.LastError, (string)null),
                        // the email already went out: a shutdown must not stop recording that, or the next pod resends it
                        CancellationToken.None);
                if (updated == 0)
                    logger.LogCritical("{Kind} {Reference} was emailed after losing its lease. A duplicate may be sent",
                        Kind(isReminder), row.Reference);
                return;
            }
            catch (Exception markException) when (attempt < MarkSentAttempts)
            {
                logger.LogWarning(
                    markException,
                    "Could not mark {Kind} {Reference} as sent (attempt {Attempt}/{MaxAttempt}); retrying",
                    Kind(isReminder),
                    row.Reference,
                    attempt,
                    MarkSentAttempts);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), CancellationToken.None);
            }
            catch (Exception markException)
            {
                logger.LogCritical(
                    markException,
                    "{Kind} {Reference} was emailed but could not be marked as sent after {Attempts} attempts. Lease expiry may cause a duplicate send",
                    Kind(isReminder),
                    row.Reference,
                    MarkSentAttempts);
            }
        }
    }

    private static PaymentEvent ReadPayment(string payload)
    {
        try
        {
            return JsonConvert.DeserializeObject<PaymentEvent>(payload)
                ?? throw new PurchaseConfirmationException(
                    PurchaseConfirmationFailure.InvalidPayload, "Purchase confirmation payload is empty");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentNullException)
        {
            throw new PurchaseConfirmationException(
                PurchaseConfirmationFailure.InvalidPayload, exception.Message, exception);
        }
    }

    private async Task<string> ResolveRecipientAsync(
        PurchaseConfirmationDelivery row, PaymentEvent payment, bool isReminder, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(row.Recipient))
            return row.Recipient;

        string email;
        try
        {
            email = (await userApi.UserEmailGetAsync(payment.UserId, cancellationToken: cancellationToken))?.Email;
        }
        catch (Exception exception)
        {
            var reason = exception is ApiException { ErrorCode: 404 }
                ? PurchaseConfirmationFailure.NoRecipient : PurchaseConfirmationFailure.RecipientLookupFailed;
            throw new PurchaseConfirmationException(reason,
                $"Could not resolve a recipient email for {Kind(isReminder)} {row.Reference} via the indexer",
                exception);
        }
        if (string.IsNullOrWhiteSpace(email))
            throw new PurchaseConfirmationException(PurchaseConfirmationFailure.NoRecipient,
                $"No account email found for {Kind(isReminder)} {row.Reference}");
        return email;
    }

    private async Task RecordFailureAsync(
        PurchaseConfirmationDelivery row, bool isReminder, Exception exception, CancellationToken cancellationToken)
    {
        // Start the backoff after the potentially slow send, while we still own the lease.
        var now = DateTime.UtcNow;
        var (reason, kind) = PurchaseConfirmationFailure.Classify(exception);
        (isReminder ? reminderAttemptFailedCount : attemptFailedCount).WithLabels(reason).Inc();
        var mismatch = PurchaseConfirmationFailure.IsMismatch(reason);
        var mismatchSince = PurchaseConfirmationFailure.MismatchSince(row.LastError);
        if (mismatch)
            mismatchSince ??= now;
        var error = PurchaseConfirmationFailure.FormatError(reason, exception, mismatchSince);
        var next = kind == PurchaseConfirmationFailureKind.Permanent
            ? null : NextRetry(row, reason, mismatch ? mismatchSince : null, now);
        var park = !next.HasValue;
        var updated = await db.PurchaseConfirmationDeliveries
            .Where(item => item.Id == row.Id && item.LeaseId == row.LeaseId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.FailedAt, park ? now : (DateTime?)null)
                .SetProperty(item => item.Attempts, row.Attempts)
                .SetProperty(item => item.NextAttemptAt, next ?? row.NextAttemptAt)
                .SetProperty(item => item.LeaseId, (Guid?)null)
                .SetProperty(item => item.LeaseUntil, (DateTime?)null)
                .SetProperty(item => item.LastError, error),
                cancellationToken);
        if (updated == 0)
            return;
        if (park)
            (isReminder ? reminderParkedCount : parkedCount).WithLabels(reason).Inc();
        logger.Log(park ? LogLevel.Error : LogLevel.Warning, exception,
            "{Kind} {Reference} failed on attempt {Attempts} ({Reason}, {FailureKind}), {Outcome}",
            Kind(isReminder), row.Reference, row.Attempts, reason, kind, park ? "parked" : "retry scheduled");
    }

    private static DateTime? NextRetry(PurchaseConfirmationDelivery row, string reason, DateTime? mismatchSince, DateTime now)
    {
        // A send timeout may follow acceptance. Never extend those sends into the 48-hour retry loop.
        if (reason == PurchaseConfirmationFailure.SmtpTimeout && row.Attempts >= MaxFastAttempts)
            return null;

        var deadline = mismatchSince + SlowRetryInterval ?? row.CreatedAt + MaxRowAge;
        if (now >= deadline)
            return null;
        var delay = row.Attempts >= MaxFastAttempts
            ? SlowRetryInterval
            : TimeSpan.FromSeconds(Math.Pow(2, Math.Min(row.Attempts, 8)));
        return now + delay < deadline ? now + delay : deadline;
    }

    /// <summary>A reminder whose term already ended by the time it would go out is obsolete: the 4-week billing has started.</summary>
    private static bool IsOutdatedReminder(PaymentEvent payment) =>
        PurchaseConfirmationEmailService.IsRenewalReminder(payment)
        && payment.SubscriptionTermEndsAt.HasValue
        && payment.SubscriptionTermEndsAt.Value.ToUniversalTime() <= DateTime.UtcNow;

    /// <summary>Closes the row without sending, keeping it as the dedupe record with the reason in LastError.</summary>
    private async Task MarkSkippedAsync(PurchaseConfirmationDelivery row, Guid leaseId, CancellationToken cancellationToken)
    {
        await db.PurchaseConfirmationDeliveries
            .Where(item => item.Id == row.Id && item.LeaseId == leaseId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.Attempts, row.Attempts)
                .SetProperty(item => item.SentAt, DateTime.UtcNow)
                .SetProperty(item => item.Recipient, (string)null)
                .SetProperty(item => item.Locale, (string)null)
                .SetProperty(item => item.Payload, (string)null)
                .SetProperty(item => item.LeaseId, (Guid?)null)
                .SetProperty(item => item.LeaseUntil, (DateTime?)null)
                .SetProperty(item => item.LastError, "skipped: the subscription term had already ended"),
                cancellationToken);
        reminderSkippedCount.Inc();
        logger.LogInformation("Renewal reminder {Reference} skipped, its term had already ended", row.Reference);
    }

    private static string Kind(bool isReminder) => isReminder ? "renewal reminder" : "purchase confirmation";
}
