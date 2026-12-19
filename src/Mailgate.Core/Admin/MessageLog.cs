using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;

namespace Mailgate.Core.Admin;

/// <summary>
/// One line of the message log. It has no subject, no body and no full recipient, so none of them can reach a page (ADM-022).
/// </summary>
public sealed record MessageLogEntry(
    Guid Id,
    string SiteId,
    string MaskedRecipient,
    MessageStatus Status,
    int Attempts,
    string? Provider,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt,
    DeliveryState? Delivery,
    string? DeliveryDetail,
    string? LastError,
    bool IsTest = false,
    bool ContentErased = false,
    int Recipients = 1,
    int Attachments = 0)
{
    /// <summary>Whether the log offers "Send again" (ADM-075, QUE-031).</summary>
    public bool CanRequeue => Status == MessageStatus.Failed && !IsTest && !ContentErased;
}

/// <summary>
/// What to list. Every filter is optional. <see cref="CreatedBefore"/> is exclusive. <see cref="Recipient"/> is a complete address, matched
/// exactly and ignoring case (ADM-024); it is never a pattern. <see cref="Tests"/>: null lists everything, true only test messages,
/// false none (PRV-025).
/// </summary>
public sealed record MessageLogQuery(
    string? SiteId = null,
    MessageStatus? Status = null,
    DeliveryState? Delivery = null,
    DateTimeOffset? CreatedFrom = null,
    DateTimeOffset? CreatedBefore = null,
    string? Recipient = null,
    bool? Tests = null);

public sealed record MessageLogPage(IReadOnlyList<MessageLogEntry> Entries, int Total);

/// <summary>A read-only view of the stored messages for the admin interface.</summary>
public interface IMessageLog
{
    /// <summary>Newest first (created time, then id), starting at <paramref name="skip"/>.</summary>
    Task<MessageLogPage> QueryAsync(MessageLogQuery query, int skip, int take, CancellationToken ct = default);
}
