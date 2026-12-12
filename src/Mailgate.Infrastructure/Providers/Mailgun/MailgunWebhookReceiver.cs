using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Mailgun;

/// <summary>
/// Reads Mailgun's event webhooks. Each body holds a "signature" object (timestamp, token, signature) next to "event-data". The
/// signature is the hex HMAC-SHA256 of timestamp + token, keyed with the account's webhook signing key (not the API key).
/// See docs/specs/webhooks.md.
/// </summary>
public sealed class MailgunWebhookReceiver : IWebhookReceiver
{
    /// <summary>Mailgun warns that webhooks can be delayed and retries them, so old timestamps are allowed for a day.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);

    private static readonly TimeSpan MaxAhead = TimeSpan.FromMinutes(5);

    private readonly byte[] _key;

    public MailgunWebhookReceiver(string signingKey)
    {
        if (string.IsNullOrWhiteSpace(signingKey))
        {
            throw new ArgumentException(
                "The Mailgun webhook signing key is missing. Set Mailgate:Webhooks:Mailgun:SigningKey.", nameof(signingKey));
        }

        _key = Encoding.UTF8.GetBytes(signingKey);
    }

    public string Provider => MailgunProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(request.Body);
        }
        catch (JsonException)
        {
            // Without a readable body there is no signature to check, so the call cannot be trusted.
            return WebhookOutcome.Unauthorized.Instance;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !IsAuthentic(root, request.Now))
            {
                return WebhookOutcome.Unauthorized.Instance;
            }

            if (!root.TryGetProperty("event-data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return WebhookOutcome.Malformed.Instance;
            }

            var item = Map(data);
            return new WebhookOutcome.Events(item is null ? [] : [item]);
        }
    }

    private bool IsAuthentic(JsonElement root, DateTimeOffset now)
    {
        if (!root.TryGetProperty("signature", out var signature) || signature.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var timestamp = WebhookSupport.Text(signature, "timestamp");
        var token = WebhookSupport.Text(signature, "token");
        var given = WebhookSupport.Text(signature, "signature");
        if (string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(given))
        {
            return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return false;
        }

        var sent = DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (sent < now - MaxAge || sent > now + MaxAhead)
        {
            return false;
        }

        byte[] givenBytes;
        try
        {
            givenBytes = Convert.FromHexString(given);
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(timestamp + token));
        return CryptographicOperations.FixedTimeEquals(expected, givenBytes);
    }

    private DeliveryEvent? Map(JsonElement data)
    {
        var kind = WebhookSupport.Text(data, "event") switch
        {
            "delivered" => DeliveryEventKind.Delivered,
            "failed" => string.Equals(WebhookSupport.Text(data, "severity"), "permanent", StringComparison.OrdinalIgnoreCase)
                ? DeliveryEventKind.HardBounce
                : DeliveryEventKind.SoftBounce,
            "permanent_fail" => DeliveryEventKind.HardBounce,
            "temporary_fail" => DeliveryEventKind.SoftBounce,
            "complained" => DeliveryEventKind.Complaint,
            "unsubscribed" => DeliveryEventKind.Unsubscribed,
            "rejected" => DeliveryEventKind.Blocked,
            _ => (DeliveryEventKind?)null,
        };

        if (kind is null)
        {
            return null;
        }

        string? messageId = null;
        if (data.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
        {
            messageId = WebhookSupport.Text(headers, "message-id");
        }

        string? detail = null;
        if (data.TryGetProperty("delivery-status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            detail = WebhookSupport.NullIfBlank(WebhookSupport.Text(status, "message"))
                ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(status, "description"));
        }

        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(messageId),
            WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "recipient")),
            kind.Value,
            detail ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "reason")),
            Time(data));
    }

    /// <summary>Mailgun's event timestamp is Unix seconds with a fraction.</summary>
    private static DateTimeOffset? Time(JsonElement data)
    {
        if (!data.TryGetProperty("timestamp", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds))
        {
            return null;
        }

        var milliseconds = Math.Round(seconds * 1000);
        return milliseconds is >= 0 and <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds) : null;
    }
}
