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

/// <summary>What happened when a provider adapter tried to send. Detail is a short reason with no message content.</summary>
public sealed record SendResult(SendOutcome Outcome, string? Detail = null)
{
    public static SendResult Sent() => new(SendOutcome.Sent);

    public static SendResult QuotaExceeded(string? detail = null) => new(SendOutcome.QuotaExceeded, detail);

    public static SendResult TransientFailure(string detail) => new(SendOutcome.TransientFailure, detail);

    public static SendResult PermanentFailure(string detail) => new(SendOutcome.PermanentFailure, detail);
}
