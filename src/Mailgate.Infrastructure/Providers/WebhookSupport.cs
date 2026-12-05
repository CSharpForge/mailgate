using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers;

/// <summary>What the four webhook receivers share: secret checks and tolerant JSON reading.</summary>
internal static class WebhookSupport
{
    public const string TokenHeader = "X-Webhook-Token";

    /// <summary>
    /// The shared secret may arrive as the header X-Webhook-Token, as a Bearer token, or as the password of Basic
    /// authentication (the form Mailjet uses). Every candidate is compared in constant time.
    /// </summary>
    public static bool SharedSecretMatches(IReadOnlyDictionary<string, string> headers, string secret)
    {
        var candidates = new List<string>();
        if (headers.TryGetValue(TokenHeader, out var token))
        {
            candidates.Add(token);
        }

        if (headers.TryGetValue("Authorization", out var authorization))
        {
            var trimmed = authorization.Trim();
            if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(trimmed["Bearer ".Length..].Trim());
            }
            else if (trimmed.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) && TryBasicPassword(trimmed["Basic ".Length..].Trim(), out var password))
            {
                candidates.Add(password);
            }
        }

        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        var matched = false;
        foreach (var candidate in candidates)
        {
            // Hashing first makes both sides the same length, so the comparison leaks nothing about the secret.
            matched |= candidate.Length > 0 && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)), expected);
        }

        return matched;
    }

    private static bool TryBasicPassword(string encoded, out string password)
    {
        password = string.Empty;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var colon = decoded.IndexOf(':');
            if (colon < 0)
            {
                return false;
            }

            password = decoded[(colon + 1)..];
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Reads a body that is one event object or an array of them; anything else is malformed.</summary>
    public static WebhookOutcome ReadEvents(string body, Func<JsonElement, DeliveryEvent?> map)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return WebhookOutcome.Malformed.Instance;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind switch
            {
                JsonValueKind.Object => new WebhookOutcome.Events(Collect([doc.RootElement], map)),
                JsonValueKind.Array => new WebhookOutcome.Events(Collect(doc.RootElement.EnumerateArray(), map)),
                _ => WebhookOutcome.Malformed.Instance,
            };
        }
        catch (JsonException)
        {
            return WebhookOutcome.Malformed.Instance;
        }
    }

    public static List<DeliveryEvent> Collect(IEnumerable<JsonElement> elements, Func<JsonElement, DeliveryEvent?> map) =>
        elements.Where(e => e.ValueKind == JsonValueKind.Object).Select(map).OfType<DeliveryEvent>().ToList();

    /// <summary>The value as text, whether the provider sent a string or a number (numbers keep every digit).</summary>
    public static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    public static DateTimeOffset? UnixSeconds(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    public static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    public static string? Id(string? raw) => ProviderMessageIds.Normalize(raw);
}
