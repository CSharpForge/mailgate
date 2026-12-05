namespace Mailgate.Core.Submission;

/// <summary>What a site sends to mailgate. Everything is nullable so missing fields can be reported, not crash binding.</summary>
public sealed record SendEmailRequest(string? To, string? Subject, string? HtmlBody, string? TextBody, string? ReplyTo);
