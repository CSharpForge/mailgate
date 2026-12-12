using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.MailerSend;

/// <summary>
/// Reads MailerSend's webhooks (version 2). MailerSend signs the raw body with HMAC-SHA256 (hex) in the Signature header, keyed
/// with the webhook's own signing secret. See docs/specs/webhooks.md.
/// </summary>
public sealed class MailerSendWebhookReceiver : IWebhookReceiver
{
    private readonly byte[] _key;

    public MailerSendWebhookReceiver(string signingSecret)
    {
        if (string.IsNullOrWhiteSpace(signingSecret))
        {
            throw new ArgumentException(
                "The MailerSend webhook signing secret is missing. Set Mailgate:Webhooks:MailerSend:SigningSecret.", nameof(signingSecret));
        }

        _key = Encoding.UTF8.GetBytes(signingSecret);
    }

    public string Provider => MailerSendProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request)
    {
        if (!IsAuthentic(request))
        {
            return WebhookOutcome.Unauthorized.Instance;
        }

        return WebhookSupport.ReadEvents(request.Body, Map);
    }

    private bool IsAuthentic(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("Signature", out var given) || string.IsNullOrWhiteSpace(given))
        {
            return false;
        }

        byte[] givenBytes;
        try
        {
            givenBytes = Convert.FromHexString(given.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(request.Body));
        return CryptographicOperations.FixedTimeEquals(expected, givenBytes);
    }

    private DeliveryEvent? Map(JsonElement element)
    {
        var kind = WebhookSupport.Text(element, "type") switch
        {
            "activity.delivered" => DeliveryEventKind.Delivered,
            "activity.deferred" => DeliveryEventKind.Deferred,
            "activity.soft_bounced" => DeliveryEventKind.SoftBounce,
            "activity.hard_bounced" => DeliveryEventKind.HardBounce,
            "activity.spam_complaint" => DeliveryEventKind.Complaint,
            "activity.unsubscribed" => DeliveryEventKind.Unsubscribed,
            "activity.suppressed" => DeliveryEventKind.Blocked,
            _ => (DeliveryEventKind?)null,
        };

        if (kind is null)
        {
            return null;
        }

        var data = element.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
        var hasData = data.ValueKind == JsonValueKind.Object;

        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(hasData ? MessageId(data) : null),
            WebhookSupport.NullIfBlank(hasData ? Recipient(data) : null),
            kind.Value,
            hasData ? Detail(data) : null,
            Time(element));
    }

    /// <summary>data.message_id (version 2), else data.email.message.id (the older nested form).</summary>
    private static string? MessageId(JsonElement data) =>
        WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "message_id"))
        ?? (Child(data, "email") is { } email && Child(email, "message") is { } message ? WebhookSupport.Text(message, "id") : null);

    /// <summary>data.recipient, else data.email as text, else data.email.recipient.email.</summary>
    private static string? Recipient(JsonElement data) =>
        WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "recipient"))
        ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(data, "email"))
        ?? (Child(data, "email") is { } email && Child(email, "recipient") is { } recipient ? WebhookSupport.Text(recipient, "email") : null);

    private static string? Detail(JsonElement data)
    {
        if (Child(data, "meta") is not { } meta)
        {
            return null;
        }

        return WebhookSupport.NullIfBlank(WebhookSupport.Text(meta, "bounce_reason"))
            ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(meta, "suppression_reason"))
            ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(meta, "unsubscribe_reason"));
    }

    private static JsonElement? Child(JsonElement element, string name) =>
        element.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Object ? child : null;

    private static DateTimeOffset? Time(JsonElement element)
    {
        var text = WebhookSupport.Text(element, "created_at");
        return text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : null;
    }
}
