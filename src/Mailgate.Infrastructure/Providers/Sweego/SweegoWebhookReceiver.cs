using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Sweego;

/// <summary>
/// Reads Sweego's webhooks. Each call is signed: HMAC-SHA256, keyed with the base64-decoded webhook secret, over
/// "{webhook-id}.{webhook-timestamp}.{raw body}", sent base64-encoded in the webhook-signature header.
/// See docs/specs/webhooks.md (HOK-090 to HOK-093).
/// </summary>
public sealed class SweegoWebhookReceiver : IWebhookReceiver
{
    /// <summary>Sweego retries every 15 minutes for about 5 hours and does not say whether a retry gets a new timestamp (HOK-091).</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);
    private static readonly TimeSpan MaxAhead = TimeSpan.FromMinutes(5);

    private readonly byte[] _key;

    public SweegoWebhookReceiver(string secret)
    {
        const string problem = "The Sweego webhook secret is missing or not valid (expected the 64-character base64 secret Sweego shows).";
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException(problem, nameof(secret));
        }

        try
        {
            _key = Convert.FromBase64String(secret.Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException(problem, nameof(secret));
        }

        if (_key.Length == 0)
        {
            throw new ArgumentException(problem, nameof(secret));
        }
    }

    public string Provider => SweegoProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request) =>
        IsAuthentic(request) ? WebhookSupport.ReadEvents(request.Body, ToEvent) : WebhookOutcome.Unauthorized.Instance;

    private bool IsAuthentic(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("webhook-id", out var id) ||
            !request.Headers.TryGetValue("webhook-timestamp", out var timestamp) ||
            !request.Headers.TryGetValue("webhook-signature", out var signature))
        {
            return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }

        var age = request.Now - DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (age > MaxAge || age < -MaxAhead)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{request.Body}"));
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(signature.Trim()), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private DeliveryEvent? ToEvent(JsonElement item)
    {
        var kind = WebhookSupport.Text(item, "event_type") switch
        {
            "delivered" => DeliveryEventKind.Delivered,
            "soft_bounce" => DeliveryEventKind.SoftBounce,
            "hard_bounce" => DeliveryEventKind.HardBounce,
            "complaint" => DeliveryEventKind.Complaint,
            "list_unsub" => DeliveryEventKind.Unsubscribed,
            _ => (DeliveryEventKind?)null,
        };
        if (kind is null)
        {
            return null;
        }

        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(WebhookSupport.Text(item, "swg_uid")),
            WebhookSupport.NullIfBlank(WebhookSupport.Text(item, "recipient")),
            kind.Value,
            WebhookSupport.NullIfBlank(WebhookSupport.Text(item, "details")),
            DateTimeOffset.TryParse(WebhookSupport.Text(item, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null);
    }
}
