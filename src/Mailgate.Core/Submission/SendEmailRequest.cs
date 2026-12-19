using System.Text.Json;

namespace Mailgate.Core.Submission;

/// <summary>
/// What a site sends to mailgate. Everything is nullable so missing fields can be reported, not crash binding. With
/// <see cref="Template"/> the subject and bodies come from the site's template, filled in with <see cref="Values"/> (templates.md TPL-004).
/// </summary>
public sealed record SendEmailRequest(
    string? To,
    string? Subject,
    string? HtmlBody,
    string? TextBody,
    string? ReplyTo,
    string? Template = null,
    IReadOnlyDictionary<string, JsonElement>? Values = null);
