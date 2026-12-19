namespace Mailgate.Client;

/// <summary>
/// An email to send. Give an HTML body, a text body or both, or make it with <see cref="FromTemplate"/> to use one of the site's
/// templates in mailgate instead.
/// </summary>
/// <param name="To">One recipient address.</param>
/// <param name="Subject">The subject line.</param>
/// <param name="HtmlBody">The HTML version of the body.</param>
/// <param name="TextBody">The plain-text version of the body.</param>
/// <param name="ReplyTo">Where replies should go. Defaults to the site's setting in mailgate.</param>
/// <param name="IdempotencyKey">
/// Optional. Sending the same key again returns the original message instead of sending twice. When left out the client makes
/// one up for this call, which is what makes its automatic retries safe.
/// </param>
public sealed record MailgateMessage(
    string To,
    string Subject,
    string? HtmlBody = null,
    string? TextBody = null,
    string? ReplyTo = null,
    string? IdempotencyKey = null)
{
    /// <summary>The name of one of the site's templates (set by <see cref="FromTemplate"/>); the subject and bodies then come from it.</summary>
    public string? Template { get; init; }

    /// <summary>The values for the template's placeholders: text, numbers or true/false.</summary>
    public IReadOnlyDictionary<string, object?>? Values { get; init; }

    /// <summary>An email that uses the site's template <paramref name="template"/>, filled in with <paramref name="values"/>.</summary>
    public static MailgateMessage FromTemplate(
        string to,
        string template,
        IReadOnlyDictionary<string, object?>? values = null,
        string? replyTo = null,
        string? idempotencyKey = null) =>
        new(to, string.Empty, ReplyTo: replyTo, IdempotencyKey: idempotencyKey) { Template = template, Values = values };
}

/// <summary>What mailgate answered to a send. Misconfiguration and outages are exceptions instead (<see cref="MailgateException"/>).</summary>
public abstract record MailgateSendResult
{
    /// <summary>Mailgate queued the message (it is not delivered yet). Replayed means this key had been used before.</summary>
    public sealed record Accepted(Guid Id, bool Replayed) : MailgateSendResult;

    /// <summary>The message was refused as invalid; Errors lists each field and what is wrong with it.</summary>
    public sealed record Invalid(IReadOnlyDictionary<string, string[]> Errors) : MailgateSendResult;

    /// <summary>The recipient is on mailgate's suppression list (bounced, complained or unsubscribed); nothing was queued.</summary>
    public sealed record Suppressed(string Reason) : MailgateSendResult;
}

/// <summary>What happened to a message. It never includes the recipient, subject or body.</summary>
public sealed record MailgateMessageStatus(
    Guid Id,
    string Status,
    int Attempts,
    string? Provider,
    DateTimeOffset? SentAt,
    string? LastError,
    string? Delivery = null,
    string? DeliveryDetail = null,
    DateTimeOffset? DeliveryUpdatedAt = null);

public enum MailgateErrorKind
{
    /// <summary>Mailgate did not accept the API key (or the address is wrong). Fix the settings.</summary>
    Unauthorized,

    /// <summary>The site sent too many requests and the retries ran out.</summary>
    RateLimited,

    /// <summary>Mailgate could not be reached or kept failing, and the retries ran out.</summary>
    Unavailable,

    /// <summary>Mailgate gave an answer this client does not understand.</summary>
    Unexpected,

    /// <summary>Mailgate refused the message as invalid (thrown by helpers that cannot return a result).</summary>
    Rejected,
}

/// <summary>Something went wrong that the caller cannot fix by changing the message. The text never contains the key or the message.</summary>
public sealed class MailgateException(MailgateErrorKind kind, int? statusCode, string message) : Exception(message)
{
    public MailgateErrorKind Kind { get; } = kind;

    /// <summary>The HTTP status mailgate answered with, when it answered.</summary>
    public int? StatusCode { get; } = statusCode;
}

public interface IMailgateClient
{
    /// <summary>Hands a message to mailgate. Temporary failures are retried safely.</summary>
    Task<MailgateSendResult> SendAsync(MailgateMessage message, CancellationToken ct = default);

    /// <summary>What happened to a message this site sent, or null when mailgate does not know it.</summary>
    Task<MailgateMessageStatus?> GetStatusAsync(Guid id, CancellationToken ct = default);
}
