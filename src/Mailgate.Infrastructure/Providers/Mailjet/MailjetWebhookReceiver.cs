using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Mailjet;

/// <summary>
/// Reads Mailjet's event callbacks. Mailjet does not sign requests; its guide recommends HTTPS with Basic authentication in the
/// callback URL, which this accepts as the shared secret. See docs/specs/webhooks.md (the payload fields are not confirmed by
/// Mailjet's documentation, so parsing is tolerant).
/// </summary>
public sealed class MailjetWebhookReceiver : IWebhookReceiver
{
    private readonly string _secret;

    public MailjetWebhookReceiver(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("The Mailjet webhook secret is missing. Set Mailgate:Webhooks:Mailjet:Secret.", nameof(secret));
        }

        _secret = secret;
    }

    public string Provider => MailjetProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request)
    {
        if (!WebhookSupport.SharedSecretMatches(request.Headers, _secret))
        {
            return WebhookOutcome.Unauthorized.Instance;
        }

        return WebhookSupport.ReadEvents(request.Body, element =>
        {
            var kind = WebhookSupport.Text(element, "event") switch
            {
                "sent" => DeliveryEventKind.Delivered,
                "bounce" => IsTrue(element, "hard_bounce") ? DeliveryEventKind.HardBounce : DeliveryEventKind.SoftBounce,
                "blocked" => DeliveryEventKind.Blocked,
                "spam" => DeliveryEventKind.Complaint,
                "unsub" => DeliveryEventKind.Unsubscribed,
                _ => (DeliveryEventKind?)null,
            };

            return kind is null
                ? null
                : new DeliveryEvent(
                    Provider,
                    WebhookSupport.Id(WebhookSupport.Text(element, "MessageID")),
                    WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "email")),
                    kind.Value,
                    Detail(element),
                    WebhookSupport.UnixSeconds(element, "time"));
        });
    }

    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed) && parsed));

    private static string? Detail(JsonElement element)
    {
        var error = WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "error"));
        var related = WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "error_related_to"));
        return error is null ? null : related is null ? error : $"{related}: {error}";
    }
}
