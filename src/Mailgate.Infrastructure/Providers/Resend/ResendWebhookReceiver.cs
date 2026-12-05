using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Resend;

/// <summary>
/// Reads Resend's webhooks, which are signed with the Svix scheme: HMAC-SHA256, keyed with the base64-decoded part of the
/// signing secret after "whsec_", over "{svix-id}.{svix-timestamp}.{raw body}", sent as space-separated "v1,{base64}" values.
/// See docs/specs/webhooks.md.
/// </summary>
public sealed class ResendWebhookReceiver : IWebhookReceiver
{
    private const string SecretPrefix = "whsec_";
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    private readonly byte[] _key;

    public ResendWebhookReceiver(string signingSecret)
    {
        var problem = "The Resend webhook signing secret is missing or not valid (expected whsec_ followed by base64). Set Mailgate:Webhooks:Resend:SigningSecret.";
        if (string.IsNullOrWhiteSpace(signingSecret) || !signingSecret.StartsWith(SecretPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException(problem, nameof(signingSecret));
        }

        try
        {
            _key = Convert.FromBase64String(signingSecret[SecretPrefix.Length..]);
        }
        catch (FormatException)
        {
            throw new ArgumentException(problem, nameof(signingSecret));
        }

        if (_key.Length == 0)
        {
            throw new ArgumentException(problem, nameof(signingSecret));
        }
    }

    public string Provider => ResendProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request)
    {
        if (!IsAuthentic(request))
        {
            return WebhookOutcome.Unauthorized.Instance;
        }

        try
        {
            using var doc = JsonDocument.Parse(request.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return WebhookOutcome.Malformed.Instance;
            }

            var item = ToEvent(doc.RootElement);
            return new WebhookOutcome.Events(item is null ? [] : [item]);
        }
        catch (JsonException)
        {
            return WebhookOutcome.Malformed.Instance;
        }
    }

    private bool IsAuthentic(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("svix-id", out var id) ||
            !request.Headers.TryGetValue("svix-timestamp", out var timestamp) ||
            !request.Headers.TryGetValue("svix-signature", out var header))
        {
            return false;
        }

        // Replay protection: the timestamp must be close to now, in either direction.
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }

        var age = request.Now - DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (age.Duration() > Tolerance)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{request.Body}"));

        var matched = false;
        foreach (var entry in header.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Only version 1 signatures are understood; others are skipped. Check every entry (no early exit).
            if (!entry.StartsWith("v1,", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                matched |= CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(entry[3..]), expected);
            }
            catch (FormatException)
            {
                // An unreadable signature simply does not match.
            }
        }

        return matched;
    }

    private DeliveryEvent? ToEvent(JsonElement root)
    {
        var type = WebhookSupport.Text(root, "type");
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var bounce = Nested(data, "bounce");
        var kind = type switch
        {
            "email.delivered" => DeliveryEventKind.Delivered,
            "email.delivery_delayed" => DeliveryEventKind.Deferred,
            "email.complained" => DeliveryEventKind.Complaint,
            "email.suppressed" => DeliveryEventKind.Blocked,
            "email.bounced" => string.Equals(bounce is { } b ? WebhookSupport.Text(b, "type") : null, "Permanent", StringComparison.OrdinalIgnoreCase)
                ? DeliveryEventKind.HardBounce
                : DeliveryEventKind.SoftBounce,
            _ => (DeliveryEventKind?)null,
        };
        if (kind is null)
        {
            return null;
        }

        var detailSource = bounce ?? Nested(data, "suppressed");
        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(WebhookSupport.Text(data, "email_id")),
            Recipient(data),
            kind.Value,
            detailSource is { } source ? WebhookSupport.NullIfBlank(WebhookSupport.Text(source, "message")) : null,
            DateTimeOffset.TryParse(WebhookSupport.Text(root, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null);
    }

    private static JsonElement? Nested(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? Recipient(JsonElement data)
    {
        if (!data.TryGetProperty("to", out var to))
        {
            return null;
        }

        return to.ValueKind switch
        {
            JsonValueKind.String => WebhookSupport.NullIfBlank(to.GetString()),
            JsonValueKind.Array when to.GetArrayLength() > 0 && to[0].ValueKind == JsonValueKind.String => WebhookSupport.NullIfBlank(to[0].GetString()),
            _ => null,
        };
    }
}
