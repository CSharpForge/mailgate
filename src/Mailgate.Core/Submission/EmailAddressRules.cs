using System.Net.Mail;

namespace Mailgate.Core.Submission;

public static class EmailAddressRules
{
    public const int MaxAddressLength = 320;

    /// <summary>One bare address: no display name, no whitespace or control characters (header injection), at most 320 characters.</summary>
    public static bool IsPlainAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxAddressLength)
        {
            return false;
        }

        if (value.Any(c => c <= ' ' || c == '\u007f'))
        {
            return false;
        }

        return MailAddress.TryCreate(value, out var parsed)
            && string.IsNullOrEmpty(parsed.DisplayName)
            && string.Equals(parsed.Address, value, StringComparison.Ordinal);
    }
}
