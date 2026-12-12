using System.Globalization;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Smtp2go;

/// <summary>
/// Reads SMTP2GO's webhooks (JSON output type). SMTP2GO does not sign requests, so a shared secret is required: SMTP2GO sends it
/// in the Authorization header configured on the webhook, or as Basic authentication in the URL. See docs/specs/webhooks.md.
/// </summary>
public sealed class Smtp2goWebhookReceiver : IWebhookReceiver
{
    private readonly string _secret;

    public Smtp2goWebhookReceiver(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("The SMTP2GO webhook secret is missing. Set Mailgate:Webhooks:Smtp2go:Secret.", nameof(secret));
        }

        _secret = secret;
    }

    public string Provider => Smtp2goProvider.ProviderName;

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
                "bounce" => string.Equals(WebhookSupport.Text(element, "bounce"), "hard", StringComparison.OrdinalIgnoreCase)
                    ? DeliveryEventKind.HardBounce
                    : DeliveryEventKind.SoftBounce,
                "spam" => DeliveryEventKind.Complaint,
                "unsubscribe" => DeliveryEventKind.Unsubscribed,
                "reject" => DeliveryEventKind.Blocked,
                _ => (DeliveryEventKind?)null,
            };

            return kind is null
                ? null
                : new DeliveryEvent(
                    Provider,
                    WebhookSupport.Id(WebhookSupport.Text(element, "email_id")),
                    WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "rcpt")),
                    kind.Value,
                    WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "message")) ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(element, "context")),
                    Time(element));
        });
    }

    /// <summary>SMTP2GO documents "time" only as a UTC timestamp, so both Unix seconds and a written date are accepted.</summary>
    private static DateTimeOffset? Time(JsonElement element)
    {
        var seconds = WebhookSupport.UnixSeconds(element, "time");
        if (seconds is not null)
        {
            return seconds;
        }

        var text = WebhookSupport.Text(element, "time");
        if (text is null)
        {
            return null;
        }

        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var asSeconds))
        {
            return asSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(asSeconds) : null;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    }
}
