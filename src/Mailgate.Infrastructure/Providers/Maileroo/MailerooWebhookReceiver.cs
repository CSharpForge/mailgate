using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Maileroo;

/// <summary>
/// Reads Maileroo's webhooks. Each call carries x-maileroo-signature: the hex HMAC-SHA256 of the raw body, keyed with the shared
/// secret Maileroo shows. See docs/specs/webhooks.md (HOK-110 to HOK-112).
/// </summary>
public sealed class MailerooWebhookReceiver : IWebhookReceiver
{
    private readonly byte[] _key;

    public MailerooWebhookReceiver(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("The Maileroo webhook secret is missing.", nameof(secret));
        }

        _key = Encoding.UTF8.GetBytes(secret.Trim());
    }

    public string Provider => MailerooProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request) =>
        IsAuthentic(request) ? WebhookSupport.ReadEvents(request.Body, ToEvent) : WebhookOutcome.Unauthorized.Instance;

    private bool IsAuthentic(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("x-maileroo-signature", out var signature))
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(request.Body));
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature.Trim()), expected);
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
            "deferred" => DeliveryEventKind.Deferred,
            "failed" => DeliveryEventKind.HardBounce,
            "rejected" => DeliveryEventKind.Blocked,
            "complained" => DeliveryEventKind.Complaint,
            _ => (DeliveryEventKind?)null,
        };
        if (kind is null)
        {
            return null;
        }

        string? recipient = null;
        string? detail = null;
        if (item.TryGetProperty("event_data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            recipient = data.TryGetProperty("to", out var to)
                ? to.ValueKind switch
                {
                    JsonValueKind.String => to.GetString(),
                    JsonValueKind.Array when to.GetArrayLength() > 0 && to[0].ValueKind == JsonValueKind.String => to[0].GetString(),
                    _ => null,
                }
                : null;
            detail = WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "reason")) ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "reject_reason"));
        }

        var at = WebhookSupport.UnixSeconds(item, "event_time");
        if (at is null && DateTimeOffset.TryParse(WebhookSupport.Text(item, "inserted_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var inserted))
        {
            at = inserted;
        }

        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(WebhookSupport.Text(item, "message_reference_id")),
            WebhookSupport.NullIfBlank(recipient),
            kind.Value,
            detail,
            at);
    }
}
