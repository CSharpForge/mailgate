using System.Text.Json;

namespace Mailgate.Core.Submission;

/// <summary>
/// What a site sends to mailgate. Everything is nullable so missing fields can be reported, not crash binding. With
/// <see cref="Template"/> the subject and bodies come from the site's template, filled in with <see cref="Values"/> (templates.md TPL-004).
/// <see cref="To"/>, <see cref="Cc"/> and <see cref="Bcc"/> are one address or several (send-api.md API-017).
/// </summary>
public sealed record SendEmailRequest(
    AddressList? To,
    string? Subject,
    string? HtmlBody,
    string? TextBody,
    string? ReplyTo,
    string? Template = null,
    IReadOnlyDictionary<string, JsonElement>? Values = null,
    AddressList? Cc = null,
    AddressList? Bcc = null,
    IReadOnlyList<AttachmentRequest>? Attachments = null);

/// <summary>One file in a request (send-api.md API-018): <see cref="Content"/> is base64.</summary>
public sealed record AttachmentRequest(string? Filename, string? ContentType, string? Content);
