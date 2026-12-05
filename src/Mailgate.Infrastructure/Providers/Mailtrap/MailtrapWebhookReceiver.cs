using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Mailtrap;

/// <summary>
/// Reads Mailtrap's webhooks. Mailtrap signs the raw body with HMAC-SHA256 (hex) in the Mailtrap-Signature header and sends batches
/// as {"events":[…]} or JSON Lines. See docs/specs/webhooks.md.
/// </summary>
public sealed class MailtrapWebhookReceiver : IWebhookReceiver
{
    private readonly byte[] _key;

    public MailtrapWebhookReceiver(string signingSecret)
    {
        if (string.IsNullOrWhiteSpace(signingSecret))
        {
            throw new ArgumentException(
                "The Mailtrap webhook signing secret is missing. Set Mailgate:Webhooks:Mailtrap:SigningSecret.", nameof(signingSecret));
        }

        _key = Encoding.UTF8.GetBytes(signingSecret);
    }

    public string Provider => MailtrapProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("Mailtrap-Signature", out var signature) || !SignatureMatches(request.Body, signature))
        {
            return WebhookOutcome.Unauthorized.Instance;
        }

        var elements = ReadElements(request.Body);
        return elements is null
            ? WebhookOutcome.Malformed.Instance
            : new WebhookOutcome.Events(WebhookSupport.Collect(elements, ToEvent));
    }

    private bool SignatureMatches(string body, string signature)
    {
        byte[] presented;
        try
        {
            presented = Convert.FromHexString(signature.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(body));
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    /// <summary>The events in the body, or null when it is not a Mailtrap payload.</summary>
    private static List<JsonElement>? ReadElements(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement.Clone();
            switch (root.ValueKind)
            {
                case JsonValueKind.Array:
                    return root.EnumerateArray().ToList();
                case JsonValueKind.Object when root.TryGetProperty("events", out var events):
                    return events.ValueKind == JsonValueKind.Array ? events.EnumerateArray().ToList() : null;
                case JsonValueKind.Object:
                    return [root];
                default:
                    return null;
            }
        }
        catch (JsonException)
        {
            // Not one JSON value: try JSON Lines, one event per line.
            var lines = new List<JsonElement>();
            foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    using var lineDoc = JsonDocument.Parse(line);
                    lines.Add(lineDoc.RootElement.Clone());
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            return lines;
        }
    }

    private DeliveryEvent? ToEvent(JsonElement element)
    {
        var kind = WebhookSupport.Text(element, "event") switch
        {
            "delivery" => DeliveryEventKind.Delivered,
            "soft bounce" or "soft_bounce" => DeliveryEventKind.SoftBounce,
            "bounce" => DeliveryEventKind.HardBounce,
            "spam" or "spam_complaint" => DeliveryEventKind.Complaint,
            "unsubscribe" => DeliveryEventKind.Unsubscribed,
            "reject" => DeliveryEventKind.Blocked,
            _ => (DeliveryEventKind?)null,
        };

        return kind is null
            ? null
            : new DeliveryEvent(
                Provider,
                WebhookSupport.Id(WebhookSupport.Text(element, "message_id")),
                WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "email")),
                kind.Value,
                WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "response")) ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "reason")),
                WebhookSupport.UnixSeconds(element, "timestamp"));
    }
}
