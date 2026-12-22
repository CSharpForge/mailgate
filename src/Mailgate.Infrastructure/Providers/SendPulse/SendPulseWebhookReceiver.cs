using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.SendPulse;

/// <summary>
/// Reads SendPulse's webhooks: one JSON event per call, signed in <c>X-Signature</c> as <c>sha256=</c> and the hex HMAC-SHA256 of the
/// raw body, keyed with the webhook's secret key. See docs/specs/webhooks.md (HOK-140 to HOK-142).
/// </summary>
public sealed class SendPulseWebhookReceiver : IWebhookReceiver
{
    private const string SignaturePrefix = "sha256=";

    private readonly byte[] _key;

    public SendPulseWebhookReceiver(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("The SendPulse webhook secret is missing.", nameof(secret));
        }

        _key = Encoding.UTF8.GetBytes(secret.Trim());
    }

    public string Provider => SendPulseProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request) =>
        IsAuthentic(request) ? WebhookSupport.ReadEvents(request.Body, ToEvent) : WebhookOutcome.Unauthorized.Instance;

    /// <summary>HOK-140.</summary>
    private bool IsAuthentic(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("X-Signature", out var header))
        {
            return false;
        }

        var signature = header.Trim();
        if (!signature.StartsWith(SignaturePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(request.Body));
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature[SignaturePrefix.Length..]), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>HOK-141, HOK-142.</summary>
    private DeliveryEvent? ToEvent(JsonElement root)
    {
        // SendPulse's email campaigns, SMS and Viber use the same event names; only the SMTP service sends mailgate's messages.
        if (WebhookSupport.Text(root, "scope") != "smtp")
        {
            return null;
        }

        var kind = WebhookSupport.Text(root, "event_type") switch
        {
            "delivered" => DeliveryEventKind.Delivered,
            // "Not delivered" gives no lasting reason, so it must not suppress the address.
            "soft_bounces" or "undelivered" => DeliveryEventKind.SoftBounce,
            "hard_bounces" => DeliveryEventKind.HardBounce,
            "spam" or "spam_by_user" => DeliveryEventKind.Complaint,
            "unsubscribed" => DeliveryEventKind.Unsubscribed,
            _ => (DeliveryEventKind?)null,
        };
        if (kind is null)
        {
            return null;
        }

        var message = Child(root, "data");
        var details = message is { } m ? Child(m, "data") : null;
        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(TextOf(message, "email_id")),
            WebhookSupport.NullIfBlank(TextOf(details, "recipient")),
            kind.Value,
            WebhookSupport.NullIfBlank(TextOf(details, "smtp_server_response")),
            DateTimeOffset.TryParse(WebhookSupport.Text(root, "occurred_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null);
    }

    private static JsonElement? Child(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? TextOf(JsonElement? element, string name) => element is { } e ? WebhookSupport.Text(e, name) : null;
}
