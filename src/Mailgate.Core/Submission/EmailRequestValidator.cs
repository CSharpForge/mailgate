using System.Globalization;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Core.Templates;

namespace Mailgate.Core.Submission;

/// <summary>Checks a send request and returns one message per invalid field (empty when valid).</summary>
public static class EmailRequestValidator
{
    public const int MaxSubjectLength = 255;
    public const int MaxBodyBytes = 256 * 1024;
    public const int MaxValues = 50;

    public static IReadOnlyDictionary<string, string> Validate(SendEmailRequest request)
    {
        var errors = new Dictionary<string, string>();

        CheckRecipients(request, errors);
        CheckAttachments(request.Attachments, errors);

        if (request.Template is not null)
        {
            // TPL-004: the template gives the subject and bodies.
            if (!TemplateAdmin.IsName(request.Template))
            {
                errors["template"] = $"Must be a template name: 1 to {TemplateAdmin.MaxNameLength} lower-case letters, digits and dashes.";
            }
            else if (request.Subject is not null || request.HtmlBody is not null || request.TextBody is not null)
            {
                errors["template"] = "Send either a template (with values) or a subject and bodies, not both.";
            }

            ReadValues(request.Values, out var valuesError);
            if (valuesError is not null)
            {
                errors["values"] = valuesError;
            }
        }
        else
        {
            if (request.Values is not null)
            {
                errors["values"] = "Values are only used with a template.";
            }

            CheckSubjectAndBodies(request.Subject, request.HtmlBody, request.TextBody, errors, "subject", "body");
        }

        if (request.ReplyTo is not null && !EmailAddressRules.IsPlainAddress(request.ReplyTo))
        {
            errors["replyTo"] = "Must be one email address, with no name, spaces or line breaks.";
        }

        return errors;
    }

    /// <summary>Every recipient in request order: <c>to</c>, then <c>cc</c>, then <c>bcc</c> (API-017, API-021).</summary>
    public static IReadOnlyList<Recipient> Recipients(SendEmailRequest request) =>
    [
        .. (request.To ?? Enumerable.Empty<string?>()).Select(a => new Recipient(a!, RecipientKind.To)),
        .. (request.Cc ?? Enumerable.Empty<string?>()).Select(a => new Recipient(a!, RecipientKind.Cc)),
        .. (request.Bcc ?? Enumerable.Empty<string?>()).Select(a => new Recipient(a!, RecipientKind.Bcc)),
    ];

    /// <summary>The attachments decoded (API-018). Call only for a request <see cref="Validate"/> accepted.</summary>
    public static IReadOnlyList<EmailAttachment> Attachments(SendEmailRequest request) =>
        (request.Attachments ?? []).Select(a => new EmailAttachment(
            a.Filename!,
            string.IsNullOrEmpty(a.ContentType) ? MessageLimits.DefaultContentType : a.ContentType,
            Convert.FromBase64String(a.Content!))).ToList();

    private static void CheckRecipients(SendEmailRequest request, Dictionary<string, string> errors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        foreach (var (key, list) in new[] { ("to", request.To), ("cc", request.Cc), ("bcc", request.Bcc) })
        {
            if (list is null)
            {
                continue;
            }

            total += list.Count;
            if (list.Any(a => !EmailAddressRules.IsPlainAddress(a)))
            {
                errors[key] = "Each address must be one email address, with no name, spaces or line breaks.";
            }
            else if (list.Any(a => !seen.Add(a!.Trim())))
            {
                errors[key] = "An address appears more than once in the message.";
            }
        }

        if (request.To is null || request.To.Count == 0)
        {
            errors["to"] = "Give at least one address: one email address, or an array of them.";
        }

        if (total > MessageLimits.MaxRecipients)
        {
            errors["recipients"] = $"At most {MessageLimits.MaxRecipients} addresses in to, cc and bcc together.";
        }
    }

    private static void CheckAttachments(IReadOnlyList<AttachmentRequest>? attachments, Dictionary<string, string> errors)
    {
        if (attachments is null)
        {
            return;
        }

        if (attachments.Count > MessageLimits.MaxAttachments)
        {
            errors["attachments"] = $"At most {MessageLimits.MaxAttachments} files.";
            return;
        }

        long bytes = 0;
        for (var i = 0; i < attachments.Count; i++)
        {
            var file = attachments[i];
            var problem = file is null ? "is missing"
                : !MessageLimits.IsFileName(file.Filename) ? "needs a file name of 1 to 255 characters, without / \\ : or a leading dot, ending in an allowed extension (such as .pdf, .png, .csv or .zip)"
                : file.ContentType is not null && !MessageLimits.IsContentType(file.ContentType) ? "has a content type that is not a type/subtype media type"
                : DecodedLength(file.Content) is not { } length ? "needs its content in base64, not empty"
                : null;
            if (problem is not null)
            {
                errors["attachments"] = $"File {i + 1} {problem}.";
                return;
            }

            bytes += DecodedLength(file!.Content)!.Value;
        }

        if (bytes > MessageLimits.MaxAttachmentBytes)
        {
            errors["attachments"] = $"The files together must be at most {MessageLimits.MaxAttachmentBytes / (1024 * 1024)} MB.";
        }
    }

    /// <summary>The decoded size of standard, padded base64 that is not empty; null when it is not that.</summary>
    private static int? DecodedLength(string? base64)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length % 4 != 0)
        {
            return null;
        }

        var buffer = new byte[base64.Length / 4 * 3];
        return Convert.TryFromBase64String(base64, buffer, out var written) && written > 0 ? written : null;
    }

    /// <summary>
    /// Checks a subject and bodies against API-004, adding an error under the given keys (TPL-006 uses this on the rendered template).
    /// </summary>
    public static void CheckSubjectAndBodies(string? subject, string? htmlBody, string? textBody, IDictionary<string, string> errors, string subjectKey, string bodyKey)
    {
        if (string.IsNullOrWhiteSpace(subject) ||
            subject.Length > MaxSubjectLength ||
            subject.Any(char.IsControl))
        {
            errors[subjectKey] = $"The subject is required, at most {MaxSubjectLength} characters, no line breaks or control characters.";
        }

        var hasBody = !string.IsNullOrWhiteSpace(htmlBody) || !string.IsNullOrWhiteSpace(textBody);
        if (!hasBody)
        {
            errors.TryAdd(bodyKey, "Provide htmlBody, textBody or both: the body must not be blank.");
        }
        else if (Encoding.UTF8.GetByteCount(htmlBody ?? string.Empty) + Encoding.UTF8.GetByteCount(textBody ?? string.Empty) > MaxBodyBytes)
        {
            errors.TryAdd(bodyKey, $"The bodies together must be at most {MaxBodyBytes / 1024} KB.");
        }
    }

    /// <summary>
    /// The template values as text (TPL-004): strings as given, numbers as written, booleans as true or false. Null with an error when there
    /// are too many, a name is not a placeholder name, or a value is not a string, number or boolean. No values is an empty set.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ReadValues(IReadOnlyDictionary<string, JsonElement>? values, out string? error)
    {
        error = null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (values is null)
        {
            return result;
        }

        if (values.Count > MaxValues)
        {
            error = $"At most {MaxValues} values.";
            return null;
        }

        foreach (var (name, value) in values)
        {
            if (!TemplateRenderer.IsName(name))
            {
                error = "Each value's name must start with a letter or _, followed by letters, digits or _ (at most 64).";
                return null;
            }

            string? text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => bool.TrueString.ToLower(CultureInfo.InvariantCulture),
                JsonValueKind.False => bool.FalseString.ToLower(CultureInfo.InvariantCulture),
                _ => null,
            };
            if (text is null)
            {
                error = "Each value must be text, a number or true/false.";
                return null;
            }

            result[name] = text;
        }

        return result;
    }
}
