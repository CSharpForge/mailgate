using System.Globalization;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.ZeptoMail;

/// <summary>
/// Reads ZeptoMail's webhooks. The owner gives the ZeptoMail webhook an authorization header with a shared secret (as for Brevo),
/// so a call is accepted only with that secret. See docs/specs/webhooks.md (HOK-140 to HOK-143).
/// </summary>
public sealed class ZeptoMailWebhookReceiver : IWebhookReceiver
{
    private readonly string _secret;

    public ZeptoMailWebhookReceiver(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("The ZeptoMail webhook secret is missing.", nameof(secret));
        }

        _secret = secret;
    }

    public string Provider => ZeptoMailProvider.ProviderName;

    /// <summary>HOK-140, HOK-143.</summary>
    public WebhookOutcome Receive(WebhookRequest request)
    {
        if (!WebhookSupport.SharedSecretMatches(request.Headers, _secret))
        {
            return WebhookOutcome.Unauthorized.Instance;
        }

        if (string.IsNullOrWhiteSpace(request.Body))
        {
            return WebhookOutcome.Malformed.Instance;
        }

        try
        {
            using var doc = JsonDocument.Parse(request.Body);
            var calls = doc.RootElement.ValueKind switch
            {
                JsonValueKind.Object => [doc.RootElement],
                JsonValueKind.Array => doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList(),
                _ => (List<JsonElement>?)null,
            };

            return calls is null ? WebhookOutcome.Malformed.Instance : new WebhookOutcome.Events([.. calls.SelectMany(Events)]);
        }
        catch (JsonException)
        {
            return WebhookOutcome.Malformed.Instance;
        }
    }

    /// <summary>One webhook call: its <c>event_message</c> entries, each with its <c>event_data</c> and their <c>details</c> (HOK-142).</summary>
    private IEnumerable<DeliveryEvent> Events(JsonElement call)
    {
        var name = EventName(call);
        foreach (var message in Items(call, "event_message"))
        {
            var info = message.TryGetProperty("email_info", out var i) && i.ValueKind == JsonValueKind.Object ? i : (JsonElement?)null;
            var id = WebhookSupport.Id(WebhookSupport.Text(message, "request_id"));

            foreach (var data in Items(message, "event_data"))
            {
                if (Kind(name ?? WebhookSupport.Text(data, "object")) is not { } kind)
                {
                    continue;
                }

                var details = Items(data, "details").ToList();
                if (details.Count == 0)
                {
                    yield return new DeliveryEvent(Provider, id, OnlyRecipient(info), kind, null, Time(null, info));
                    continue;
                }

                foreach (var detail in details)
                {
                    var email = WebhookSupport.NullIfBlank(WebhookSupport.Text(detail, "bounced_recipient"))
                        ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(detail, "to"))
                        ?? OnlyRecipient(info);
                    var reason = WebhookSupport.NullIfBlank(WebhookSupport.Text(detail, "diagnostic_message"))
                        ?? WebhookSupport.NullIfBlank(WebhookSupport.Text(detail, "reason"));
                    yield return new DeliveryEvent(Provider, id, email, kind, reason, Time(detail, info));
                }
            }
        }
    }

    /// <summary>HOK-141: <c>event_name</c> as text or the first text of a list.</summary>
    private static string? EventName(JsonElement call)
    {
        if (!call.TryGetProperty("event_name", out var name))
        {
            return null;
        }

        return name.ValueKind switch
        {
            JsonValueKind.String => WebhookSupport.NullIfBlank(name.GetString()),
            JsonValueKind.Array => name.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => WebhookSupport.NullIfBlank(n.GetString())).FirstOrDefault(n => n is not null),
            _ => null,
        };
    }

    /// <summary>HOK-141.</summary>
    private static DeliveryEventKind? Kind(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "hardbounce" => DeliveryEventKind.HardBounce,
        "softbounce" => DeliveryEventKind.SoftBounce,
        "fbl_compliant" or "fbl_complaint" => DeliveryEventKind.Complaint,
        "email_delivered" or "delivered" => DeliveryEventKind.Delivered,
        _ => null,
    };

    /// <summary>A property that may be one object or a list of objects.</summary>
    private static IEnumerable<JsonElement> Items(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.Object => [value],
            JsonValueKind.Array => value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList(),
            _ => [],
        };
    }

    /// <summary>HOK-142: <c>email_info.to</c> only when it lists exactly one address, so one bounce never suppresses every recipient.</summary>
    private static string? OnlyRecipient(JsonElement? info)
    {
        if (info is not { } email || !email.TryGetProperty("to", out var to))
        {
            return null;
        }

        var addresses = new List<string>();
        foreach (var entry in to.ValueKind == JsonValueKind.Array ? to.EnumerateArray().ToList() : [to])
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("email_address", out var inner))
            {
                continue;
            }

            // Either {"email_address": {"address"}} per entry, or {"email_address": [{"address"}, ...]}.
            foreach (var box in inner.ValueKind == JsonValueKind.Array ? inner.EnumerateArray().ToList() : [inner])
            {
                if (box.ValueKind == JsonValueKind.Object && WebhookSupport.NullIfBlank(WebhookSupport.Text(box, "address")) is { } address)
                {
                    addresses.Add(address);
                }
            }
        }

        return addresses.Count == 1 ? addresses[0] : null;
    }

    private static DateTimeOffset? Time(JsonElement? detail, JsonElement? info)
    {
        var text = (detail is { } d ? WebhookSupport.Text(d, "time") : null) ?? (info is { } i ? WebhookSupport.Text(i, "processed_time") : null);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
    }
}
