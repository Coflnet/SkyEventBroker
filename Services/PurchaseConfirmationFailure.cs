using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text.RegularExpressions;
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
    public const string Database = "database";
    public const string InvalidPayload = "invalid_payload";
    public const string Other = "other";

    /// <summary>The complete, low-cardinality reason set (metric label values).</summary>
    public static readonly IReadOnlyList<string> Reasons =
    [
        AgreementMismatch, TermsMismatch, WithdrawalMismatch, DocumentsNotLoaded, NoRecipient,
        RecipientLookupFailed, SmtpNotConfigured, SmtpRejectedRecipient, SmtpError, Database, InvalidPayload, Other
    ];

    public static bool IsMismatch(string reason) =>
        reason is AgreementMismatch or TermsMismatch or WithdrawalMismatch;

    // SmtpClient includes the enhanced status in the message, even for relay-wide RCPT failures.
    private static readonly Regex EnhancedStatus = new(@"(?<!\S)[245]\.\d{1,3}\.\d{1,3}(?!\S)");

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
    /// The persisted LastError form. The reason is a prefix (no extra column, so no manual
    /// production migration is needed): <c>[reason] Type: message</c>.
    /// </summary>
    public static string FormatError(string reason, Exception exception)
    {
        var error = $"[{reason}] {exception.GetType().Name}: {exception.Message}";
        return error.Length > 2000 ? error[..2000] : error;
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
        SmtpFailedRecipientException recipient when !string.IsNullOrWhiteSpace(recipient.FailedRecipient)
            && (int)recipient.StatusCode is >= 500 and < 600
            && EnhancedStatus.Match(recipient.Message).Value is "5.1.1" or "5.1.10" or "5.1.0" or "5.2.1"
            => SmtpRejectedRecipient,
        SmtpException or SocketException or IOException or TimeoutException or OperationCanceledException => SmtpError,
        ApiException { ErrorCode: 404 } => NoRecipient,
        ApiException or HttpRequestException => RecipientLookupFailed,
        DbException or DbUpdateException => Database,
        _ => null
    };
}
