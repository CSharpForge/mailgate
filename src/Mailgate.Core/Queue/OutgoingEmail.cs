namespace Mailgate.Core.Queue;

/// <summary>What a provider needs to send one message. The From address is the shared sending domain, added by the adapter.</summary>
public sealed record OutgoingEmail(
    string To,
    string FromName,
    string? ReplyTo,
    string Subject,
    string? HtmlBody,
    string? TextBody);
