namespace Mailgate.Client;

/// <summary>
/// An email to send. Give an HTML body, a text body or both, or make it with <see cref="FromTemplate"/> to use one of the site's
/// templates in mailgate instead.
/// </summary>
/// <param name="To">The recipient address (the first one, when <see cref="MoreTo"/> adds others).</param>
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

    /// <summary>More To addresses after <see cref="MailgateMessage.To"/>. Every recipient sees every To and CC address.</summary>
    public IReadOnlyList<string>? MoreTo { get; init; }

    /// <summary>CC addresses.</summary>
    public IReadOnlyList<string>? Cc { get; init; }

    /// <summary>BCC addresses: they receive the message, and no other recipient sees them.</summary>
    public IReadOnlyList<string>? Bcc { get; init; }

    /// <summary>
    /// Files to send with the message. Mailgate allows at most 50 addresses in all, 32 files and 10 MB of files, with extensions such
    /// as pdf, png, jpg, csv, txt, docx, xlsx and zip; anything else comes back as <see cref="MailgateSendResult.Invalid"/>.
    /// </summary>
    public IReadOnlyList<MailgateAttachment>? Attachments { get; init; }

    /// <summary>An email that uses the site's template <paramref name="template"/>, filled in with <paramref name="values"/>.</summary>
    public static MailgateMessage FromTemplate(
        string to,
        string template,
        IReadOnlyDictionary<string, object?>? values = null,
        string? replyTo = null,
        string? idempotencyKey = null) =>
        new(to, string.Empty, ReplyTo: replyTo, IdempotencyKey: idempotencyKey) { Template = template, Values = values };
}

/// <summary>A file sent with a message. <paramref name="ContentType"/> defaults to application/octet-stream in mailgate.</summary>
public sealed record MailgateAttachment(string FileName, byte[] Content, string? ContentType = null);

/// <summary>What mailgate answered to a send. Misconfiguration and outages are exceptions instead (<see cref="MailgateException"/>).</summary>
public abstract record MailgateSendResult
{
    /// <summary>Mailgate queued the message (it is not delivered yet). Replayed means this key had been used before.</summary>
    public sealed record Accepted(Guid Id, bool Replayed) : MailgateSendResult;

    /// <summary>The message was refused as invalid; Errors lists each field and what is wrong with it.</summary>
    public sealed record Invalid(IReadOnlyDictionary<string, string[]> Errors) : MailgateSendResult;

    /// <summary>
    /// Every To recipient is on mailgate's suppression list (bounced, complained or unsubscribed); nothing was queued. When only some
    /// recipients are, the message is accepted without them and its status marks them.
    /// </summary>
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
    DateTimeOffset? DeliveryUpdatedAt = null,
    IReadOnlyList<MailgateRecipientStatus>? Recipients = null);

/// <summary>One recipient of a message, in the order they were given (To, then CC, then BCC). It never includes the address.</summary>
/// <param name="Kind">To, Cc or Bcc.</param>
/// <param name="Suppressed">The address was on the suppression list, so it was left out.</param>
public sealed record MailgateRecipientStatus(
    string Kind,
    bool Suppressed,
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
