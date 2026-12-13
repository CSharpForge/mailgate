using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mailgate.Infrastructure.Providers;

/// <summary>Small text helpers the newer HTTP adapters share (display names, error texts, quota wording).</summary>
internal static class ProviderText
{
    /// <summary>A quota, a credit, or a sending limit that is reached or exceeded; not "limited to 5 headers".</summary>
    private static readonly Regex QuotaWording = new(
        @"quota|credit|limit\s+(?:is\s+|has\s+been\s+)?(?:reached|exceeded)|(?:daily|monthly|sending|account)\s+limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static bool SpeaksOfQuota(string? text) => text is not null && QuotaWording.IsMatch(text);

    /// <summary>The display name reduced to letters, digits, spaces and . - _ ' &amp;; null when nothing is left.</summary>
    public static string? SafeName(string name)
    {
        var safe = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '\'' or '&')
            {
                safe.Append(c);
            }
        }

        var text = safe.ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>One string property of a JSON object body, or null when the body is not such an object.</summary>
    public static string? JsonText(string body, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? WebhookSupport.Text(doc.RootElement, name) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
