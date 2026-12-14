using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Mail;
using System.Net.Sockets;
using Coflnet.Sky.Indexer.Client.Client;
using Microsoft.EntityFrameworkCore;

namespace Coflnet.Sky.EventBroker.Services;

internal enum PurchaseConfirmationFailureKind
{
    /// <summary>Retrying may succeed (SMTP down, documents still loading, ...).</summary>
    Transient,
    /// <summary>Retrying can never succeed; the row is parked right away.</summary>
    Permanent
}

/// <summary>
/// Carries a fixed <see cref="PurchaseConfirmationFailure"/> reason from the throw site, so the
/// classification never depends on parsing English messages.
/// </summary>
internal sealed class PurchaseConfirmationException : InvalidOperationException
{
    public PurchaseConfirmationException(string reason, string message, Exception inner = null)
        : base(message, inner)
    {
        Reason = reason;
    }

    public string Reason { get; }
}

internal static class PurchaseConfirmationFailure
{
    public const string AgreementMismatch = "agreement_mismatch";
    public const string TermsMismatch = "terms_mismatch";
    public const string WithdrawalMismatch = "withdrawal_mismatch";
    public const string DocumentsNotLoaded = "documents_not_loaded";
    public const string NoRecipient = "no_recipient";
    public const string RecipientLookupFailed = "recipient_lookup_failed";
    public const string SmtpNotConfigured = "smtp_not_configured";
    public const string SmtpRejectedRecipient = "smtp_rejected_recipient";
    public const string SmtpError = "smtp_error";
    public const string SmtpTimeout = "smtp_timeout";
    public const string Database = "database";
    public const string InvalidPayload = "invalid_payload";
    public const string Other = "other";

    /// <summary>The complete, low-cardinality reason set (metric label values).</summary>
    public static readonly IReadOnlyList<string> Reasons =
    [
        AgreementMismatch, TermsMismatch, WithdrawalMismatch, DocumentsNotLoaded, NoRecipient,
        RecipientLookupFailed, SmtpNotConfigured, SmtpRejectedRecipient, SmtpError, SmtpTimeout, Database, InvalidPayload, Other
    ];

    public static bool IsMismatch(string reason) =>
        reason is AgreementMismatch or TermsMismatch or WithdrawalMismatch;

    private static bool IsRejectedMailbox(SmtpFailedRecipientException failure)
    {
        if (string.IsNullOrWhiteSpace(failure.FailedRecipient) || (int)failure.StatusCode is < 500 or >= 600)
            return false;

        // SmtpClient exposes the reply only after a localized prefix. Match that exact
        // prefix so a reference to a mailbox code later in a policy error cannot park it.
        var prefix = new SmtpFailedRecipientException(failure.StatusCode, failure.FailedRecipient, "").Message;
        if (!failure.Message.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var reply = failure.Message.AsSpan(prefix.Length).TrimStart(" \t");
        var end = reply.IndexOfAny(' ', '\t');
        return (end < 0 ? reply : reply[..end]) is "5.1.1" or "5.1.10" or "5.2.1";
    }

    public static (string Reason, PurchaseConfirmationFailureKind Kind) Classify(Exception exception)
    {
        // Walk from the outside in so the outermost tagged exception wins.
        for (var current = exception; current != null; current = current.InnerException)
        {
            var reason = ClassifySingle(current);
            if (reason != null)
                return (reason, reason is SmtpRejectedRecipient or InvalidPayload
                    ? PurchaseConfirmationFailureKind.Permanent
                    : PurchaseConfirmationFailureKind.Transient);
        }
        return (Other, PurchaseConfirmationFailureKind.Transient);
    }

    /// <summary>
    /// Keep retry metadata before the potentially truncated exception text.
    /// </summary>
    public static string FormatError(string reason, Exception exception, DateTime? mismatchSince = null)
    {
        var timing = mismatchSince.HasValue ? $"mismatchSince={mismatchSince:O} " : "";
        var error = $"[{reason}] {timing}{exception.GetType().Name}: {exception.Message}";
        return error.Length > 2000 ? error[..2000] : error;
    }

    public static DateTime? MismatchSince(string lastError)
    {
        const string marker = "mismatchSince=";
        var fields = lastError?.Split(' ', 3);
        if (fields is not { Length: >= 2 } || !fields[1].StartsWith(marker, StringComparison.Ordinal))
            return null;
        return DateTime.TryParseExact(fields[1].AsSpan(marker.Length), "O", CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var since) ? since : null;
    }

    /// <summary>Reads the reason back from a <see cref="FormatError"/> string (null for old rows).</summary>
    public static string ParseReason(string lastError)
    {
        if (lastError == null || !lastError.StartsWith('['))
            return null;
        var end = lastError.IndexOf(']');
        if (end < 2)
            return null;
        var reason = lastError[1..end];
        return Reasons.Contains(reason) ? reason : null;
    }

    private static string ClassifySingle(Exception exception) => exception switch
    {
        PurchaseConfirmationException tagged => Reasons.Contains(tagged.Reason) ? tagged.Reason : Other,
        SmtpFailedRecipientException recipient when IsRejectedMailbox(recipient) => SmtpRejectedRecipient,
        SmtpException smtp when smtp.GetBaseException() is TimeoutException
            or SocketException { SocketErrorCode: SocketError.TimedOut } => SmtpTimeout,
        SmtpException or SocketException or IOException or TimeoutException or OperationCanceledException => SmtpError,
        ApiException { ErrorCode: 404 } => NoRecipient,
        ApiException or HttpRequestException => RecipientLookupFailed,
        DbException or DbUpdateException => Database,
        _ => null
    };
}
