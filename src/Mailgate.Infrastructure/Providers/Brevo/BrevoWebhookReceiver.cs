using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Brevo;

/// <summary>Reads Brevo's transactional webhooks. Brevo does not sign requests, so a shared secret is required. See docs/specs/webhooks.md.</summary>
public sealed class BrevoWebhookReceiver : IWebhookReceiver
{
    private readonly string _secret;

    public BrevoWebhookReceiver(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("The Brevo webhook secret is missing. Set Mailgate:Webhooks:Brevo:Secret.", nameof(secret));
        }

        _secret = secret;
    }

    public string Provider => BrevoProvider.ProviderName;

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
                "delivered" => DeliveryEventKind.Delivered,
                "deferred" => DeliveryEventKind.Deferred,
                "soft_bounce" => DeliveryEventKind.SoftBounce,
                "hard_bounce" => DeliveryEventKind.HardBounce,
                "invalid_email" => DeliveryEventKind.InvalidAddress,
                "blocked" => DeliveryEventKind.Blocked,
                "spam" => DeliveryEventKind.Complaint,
                "unsubscribed" => DeliveryEventKind.Unsubscribed,
                _ => (DeliveryEventKind?)null,
            };

            return kind is null
                ? null
                : new DeliveryEvent(
                    Provider,
                    WebhookSupport.Id(WebhookSupport.Text(element, "message-id")),
                    WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "email")),
                    kind.Value,
                    WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "reason")),
                    WebhookSupport.UnixSeconds(element, "ts_event") ?? WebhookSupport.UnixSeconds(element, "ts"));
        });
    }
}
