using System.Globalization;
using System.Text;
using System.Text.Json;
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

        if (!EmailAddressRules.IsPlainAddress(request.To))
        {
            errors["to"] = "Must be one email address, with no name, spaces or line breaks.";
        }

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
