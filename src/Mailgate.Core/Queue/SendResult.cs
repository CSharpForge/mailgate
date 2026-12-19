using Mailgate.Core.Delivery;

namespace Mailgate.Core.Queue;

public enum SendOutcome
{
    Sent,

    /// <summary>The provider's free quota or rate limit is gone. Try another provider.</summary>
    QuotaExceeded,

    /// <summary>Might work later (timeout, provider outage). Retry with delay.</summary>
    TransientFailure,

    /// <summary>Will never work (invalid recipient, rejected content). Do not retry.</summary>
    PermanentFailure,
}

/// <summary>
/// What happened when a provider adapter tried to send. Detail is a short reason with no message content.
/// ProviderMessageId is the id the provider gave an accepted message (used to match its later delivery reports).
/// </summary>
public sealed record SendResult(SendOutcome Outcome, string? Detail = null, string? ProviderMessageId = null)
{
    /// <summary>The provider says its key or account needs the owner's attention (alerts.md ALR-003).</summary>
    public bool NeedsOwner { get; init; }

    /// <summary>
    /// The id a provider gave each address, lower case, when it gives one per recipient (Mailjet, AhaSend; delivery.md DLV-009).
    /// Recipients without one keep <see cref="ProviderMessageId"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string>? RecipientIds { get; init; }

    public static SendResult Sent(string? providerMessageId = null) =>
        new(SendOutcome.Sent, null, ProviderMessageIds.Normalize(providerMessageId));

    public static SendResult QuotaExceeded(string? detail = null) => new(SendOutcome.QuotaExceeded, detail);

    public static SendResult TransientFailure(string detail) => new(SendOutcome.TransientFailure, detail);

    public static SendResult PermanentFailure(string detail) => new(SendOutcome.PermanentFailure, detail);
}
