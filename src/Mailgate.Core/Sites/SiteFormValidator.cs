using System.Globalization;
using Mailgate.Core.Access;
using Mailgate.Core.Submission;

namespace Mailgate.Core.Sites;

/// <summary>What the owner typed into a site form. Every value is raw text.</summary>
public sealed record SiteForm(string? Id, string? DisplayName, string? ReplyTo, string? RatePerMinute, string? AllowedNetworks, string? FromAddress = null);

/// <summary>The cleaned values (meaningful only when <see cref="Errors"/> is empty) and one message per field that is not acceptable.</summary>
public sealed record SiteFormResult(
    IReadOnlyDictionary<string, string> Errors,
    string Id,
    string DisplayName,
    string? ReplyTo,
    int RatePerMinute,
    IReadOnlyList<string> AllowedNetworks,
    string? FromAddress = null);

/// <summary>Checks a site form. Field names in the errors: Id, DisplayName, ReplyTo, FromAddress, RatePerMinute, AllowedNetworks.</summary>
public static class SiteFormValidator
{
    public const int MaxRatePerMinute = 100_000;
    public const int MaxNetworks = 50;

    public static SiteFormResult Validate(SiteForm form, bool creating, IEnumerable<string> existingIds)
    {
        var errors = new Dictionary<string, string>();

        var id = (form.Id ?? string.Empty).Trim();
        if (creating)
        {
            if (id.Length is 0 or > ApiKeyAuthenticator.MaxIdLength || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                errors["Id"] = $"Required: 1 to {ApiKeyAuthenticator.MaxIdLength} letters, digits, dots, dashes or underscores.";
            }
            else if (existingIds.Any(existing => string.Equals(existing, id, StringComparison.OrdinalIgnoreCase)))
            {
                errors["Id"] = "That id is already used by a site (ids are never reused, even by a disabled site).";
            }
        }

        var name = (form.DisplayName ?? string.Empty).Trim();
        if (name.Length is 0 or > ApiKeyAuthenticator.MaxDisplayNameLength || name.Any(char.IsControl))
        {
            errors["DisplayName"] = $"Required: 1 to {ApiKeyAuthenticator.MaxDisplayNameLength} characters, no line breaks or control characters.";
        }

        string? replyTo = null;
        var replyToText = (form.ReplyTo ?? string.Empty).Trim();
        if (replyToText.Length > 0)
        {
            if (replyToText.Length > ApiKeyAuthenticator.MaxReplyToLength || !EmailAddressRules.IsPlainAddress(replyToText))
            {
                errors["ReplyTo"] = "Must be one email address, with no name, spaces or line breaks (or leave it empty).";
            }
            else
            {
                replyTo = replyToText;
            }
        }

        // SIT-010: every site sends from its own From address; there is no shared one.
        string? fromAddress = null;
        var fromText = (form.FromAddress ?? string.Empty).Trim();
        if (fromText.Length == 0)
        {
            errors["FromAddress"] = "Required: the email address this site sends from, on a domain verified at your providers.";
        }
        else if (!EmailAddressRules.IsPlainAddress(fromText))
        {
            errors["FromAddress"] = "Must be one email address on a domain verified at your providers, with no name, spaces or line breaks.";
        }
        else
        {
            fromAddress = fromText;
        }

        var rate = 0;
        if (!int.TryParse((form.RatePerMinute ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out rate) || rate is < 1 or > MaxRatePerMinute)
        {
            errors["RatePerMinute"] = $"Must be a whole number from 1 to {MaxRatePerMinute}.";
        }

        var networks = SplitNetworks(form.AllowedNetworks);
        if (networks.Count > MaxNetworks)
        {
            errors["AllowedNetworks"] = $"At most {MaxNetworks} addresses or ranges.";
        }
        else
        {
            foreach (var entry in networks)
            {
                try
                {
                    NetworkAllowList.Parse([entry], "AllowedNetworks");
                }
                catch (ArgumentException)
                {
                    errors["AllowedNetworks"] = $"'{entry}' is not an address (192.168.1.5) or a range (192.168.0.0/16).";
                    break;
                }
            }
        }

        return new SiteFormResult(errors, id, name, replyTo, rate, networks, fromAddress);
    }

    /// <summary>Entries may be separated by commas, semicolons, spaces or line breaks; repeats are dropped.</summary>
    private static List<string> SplitNetworks(string? text) =>
        (text ?? string.Empty)
            .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
