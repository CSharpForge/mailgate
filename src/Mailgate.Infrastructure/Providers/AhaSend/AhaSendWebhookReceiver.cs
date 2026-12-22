using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.AhaSend;

/// <summary>
/// Reads AhaSend's webhooks, signed with the Standard Webhooks scheme: HMAC-SHA256 over "{webhook-id}.{webhook-timestamp}.{raw body}",
/// keyed with the secret's own UTF-8 bytes (prefix included, not base64-decoded, as AhaSend documents), sent as space-separated
/// "v1,{base64}" values. See docs/specs/webhooks.md (HOK-100 to HOK-104).
/// </summary>
public sealed class AhaSendWebhookReceiver : IWebhookReceiver
{
    private const string SecretPrefix = "aha-whsec-";
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    private readonly byte[] _key;

    public AhaSendWebhookReceiver(string secret)
    {
        var trimmed = secret?.Trim() ?? string.Empty;
        if (!trimmed.StartsWith(SecretPrefix, StringComparison.Ordinal) || trimmed.Length == SecretPrefix.Length)
        {
            throw new ArgumentException("The AhaSend webhook secret is missing or not valid (it starts with aha-whsec-).", nameof(secret));
        }

        _key = Encoding.UTF8.GetBytes(trimmed);
    }

    public string Provider => AhaSendProvider.ProviderName;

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
        if (!request.Headers.TryGetValue("webhook-id", out var id) ||
            !request.Headers.TryGetValue("webhook-timestamp", out var timestamp) ||
            !request.Headers.TryGetValue("webhook-signature", out var header))
        {
            return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            (request.Now - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() > Tolerance)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{request.Body}"));
        var matched = false;
        foreach (var entry in header.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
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

    /// <summary>
    /// HOK-104: a complaint about, or an unsubscribe from, a transactional email. Suppressions with another origin are bounces (which
    /// have their own event), AhaSend's own expiring blocks, or entries added by hand.
    /// </summary>
    private static DeliveryEventKind? RecipientsChoice(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            WebhookSupport.Text(data, "origin") != "recipient")
        {
            return null;
        }

        return string.Equals(WebhookSupport.Text(data, "reason"), "FBL Complaint Report", StringComparison.OrdinalIgnoreCase)
            ? DeliveryEventKind.Complaint
            : DeliveryEventKind.Unsubscribed;
    }

    private DeliveryEvent? ToEvent(JsonElement root)
    {
        var kind = WebhookSupport.Text(root, "type") switch
        {
            "message.delivered" => DeliveryEventKind.Delivered,
            "message.transient_error" => DeliveryEventKind.Deferred,
            "message.bounced" => DeliveryEventKind.HardBounce,
            "message.failed" => DeliveryEventKind.SoftBounce,
            "message.suppressed" => DeliveryEventKind.Blocked,
            "message.complained" => DeliveryEventKind.Complaint,
            "message.unsubscribed" => DeliveryEventKind.Unsubscribed,
            "suppression.created" => RecipientsChoice(root),
            _ => (DeliveryEventKind?)null,
        };
        if (kind is null || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? detail = null;
        if (data.TryGetProperty("delivery_attempt", out var attempt) && attempt.ValueKind == JsonValueKind.Object)
        {
            detail = WebhookSupport.NullIfBlank(WebhookSupport.Text(attempt, "response")) ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(attempt, "description"));
        }

        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(WebhookSupport.Text(data, "id")),
            WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "recipient")),
            kind.Value,
            detail ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "reason")),
            DateTimeOffset.TryParse(WebhookSupport.Text(root, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null);
    }
}
