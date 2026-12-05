using System.Net.Mail;
using System.Text;

namespace Mailgate.Core.Submission;

/// <summary>Checks a send request and returns one message per invalid field (empty when valid).</summary>
public static class EmailRequestValidator
{
    public const int MaxAddressLength = 320;
    public const int MaxSubjectLength = 255;
    public const int MaxBodyBytes = 256 * 1024;

    public static IReadOnlyDictionary<string, string> Validate(SendEmailRequest request)
    {
        var errors = new Dictionary<string, string>();

        if (!IsPlainAddress(request.To))
        {
            errors["to"] = "Must be one email address, with no name, spaces or line breaks.";
        }

        if (string.IsNullOrWhiteSpace(request.Subject) ||
            request.Subject.Length > MaxSubjectLength ||
            request.Subject.Any(char.IsControl))
        {
            errors["subject"] = $"Required, at most {MaxSubjectLength} characters, no line breaks or control characters.";
        }

        var hasBody = !string.IsNullOrWhiteSpace(request.HtmlBody) || !string.IsNullOrWhiteSpace(request.TextBody);
        if (!hasBody)
        {
            errors["body"] = "Provide htmlBody, textBody or both.";
        }
        else if (BodyBytes(request) > MaxBodyBytes)
        {
            errors["body"] = $"The bodies together must be at most {MaxBodyBytes / 1024} KB.";
        }

        if (request.ReplyTo is not null && !IsPlainAddress(request.ReplyTo))
        {
            errors["replyTo"] = "Must be one email address, with no name, spaces or line breaks.";
        }

        return errors;
    }

    private static long BodyBytes(SendEmailRequest request) =>
        Encoding.UTF8.GetByteCount(request.HtmlBody ?? string.Empty) +
        Encoding.UTF8.GetByteCount(request.TextBody ?? string.Empty);

    private static bool IsPlainAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxAddressLength)
        {
            return false;
        }

        // Spaces, tabs, CR/LF and other control characters would allow header injection or multiple recipients.
        if (value.Any(c => c <= ' ' || c == '\u007f'))
        {
            return false;
        }

        return MailAddress.TryCreate(value, out var parsed)
            && string.IsNullOrEmpty(parsed.DisplayName)
            && string.Equals(parsed.Address, value, StringComparison.Ordinal);
    }
}
