namespace Mailgate.Core.Queue;

/// <summary>
/// What a provider needs to send one message. <see cref="FromAddress"/> is the site's own From address (SIT-010, API-015); when it is null
/// the adapter sends from the shared From address (PRV-004, PRV-018).
/// </summary>
public sealed record OutgoingEmail(
    string To,
    string FromName,
    string? ReplyTo,
    string Subject,
    string? HtmlBody,
    string? TextBody,
    string? FromAddress = null);
