using System.Globalization;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Postmark;

/// <summary>
/// Reads Postmark's webhooks (Bounce, SpamComplaint, Delivery, SubscriptionChange). Postmark does not sign webhooks; it recommends
/// Basic authentication in the webhook URL, so a shared secret is required (the Basic password, or the same forms as Brevo).
/// See docs/specs/webhooks.md (HOK-120 to HOK-123).
/// </summary>
public sealed class PostmarkWebhookReceiver : IWebhookReceiver
{
    private readonly string _secret;

    public PostmarkWebhookReceiver(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("The Postmark webhook secret is missing.", nameof(secret));
        }

        _secret = secret;
    }

    public string Provider => PostmarkProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request) =>
        WebhookSupport.SharedSecretMatches(request.Headers, _secret)
            ? WebhookSupport.ReadEvents(request.Body, ToEvent)
            : WebhookOutcome.Unauthorized.Instance;

    private DeliveryEvent? ToEvent(JsonElement item)
    {
        var record = WebhookSupport.Text(item, "RecordType");
        var (kind, recipientField, timeField) = record switch
        {
            "Bounce" => (BounceKind(WebhookSupport.Text(item, "Type")), "Email", "BouncedAt"),
            "SpamComplaint" => (DeliveryEventKind.Complaint, "Email", "BouncedAt"),
            "Delivery" => (DeliveryEventKind.Delivered, "Recipient", "DeliveredAt"),
            "SubscriptionChange" => (Unsubscribed(item), "Recipient", "ChangedAt"),
            _ => ((DeliveryEventKind?)null, "", ""),
        };
        if (kind is null)
        {
            return null;
        }

        var detail = WebhookSupport.NullIfBlank(WebhookSupport.Text(item, "Details")) ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(item, "Description"));
        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(WebhookSupport.Text(item, "MessageID")),
            WebhookSupport.NullIfBlank(WebhookSupport.Text(item, recipientField)),
            kind.Value,
            detail,
            DateTimeOffset.TryParse(WebhookSupport.Text(item, timeField), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null);
    }

    /// <summary>HOK-121: Postmark's bounce types (https://postmarkapp.com/developer/api/bounce-api#bounce-types).</summary>
    private static DeliveryEventKind? BounceKind(string? type) => type switch
    {
        "HardBounce" => DeliveryEventKind.HardBounce,
        "BadEmailAddress" => DeliveryEventKind.InvalidAddress,
        "SoftBounce" or "Transient" or "DnsError" => DeliveryEventKind.SoftBounce,
        "Blocked" or "ManuallyDeactivated" or "DMARCPolicy" => DeliveryEventKind.Blocked,
        "Unsubscribe" => DeliveryEventKind.Unsubscribed,
        _ => null,
    };

    /// <summary>HOK-122: only a suppression the recipient or owner asked for is an unsubscribe; bounces and complaints arrive on their own.</summary>
    private static DeliveryEventKind? Unsubscribed(JsonElement item) =>
        item.TryGetProperty("SuppressSending", out var suppress) && suppress.ValueKind == JsonValueKind.True &&
        string.Equals(WebhookSupport.Text(item, "SuppressionReason"), "ManualSuppression", StringComparison.Ordinal)
            ? DeliveryEventKind.Unsubscribed
            : null;
}
