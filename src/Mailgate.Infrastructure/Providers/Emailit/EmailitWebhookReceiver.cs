using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Providers.Emailit;

/// <summary>
/// Reads Emailit's webhooks: a JSON array of events, signed in <c>X-Emailit-Signature</c> with the hex HMAC-SHA256 of
/// "{X-Emailit-Timestamp}.{raw body}", keyed with the whole webhook secret as text (whsec_ prefix included, not decoded).
/// See docs/specs/webhooks.md (HOK-130 to HOK-133).
/// </summary>
public sealed class EmailitWebhookReceiver : IWebhookReceiver
{
    private const string SecretPrefix = "whsec_";
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    private readonly byte[] _key;

    public EmailitWebhookReceiver(string secret)
    {
        var trimmed = secret?.Trim() ?? string.Empty;
        if (!trimmed.StartsWith(SecretPrefix, StringComparison.Ordinal) || trimmed.Length == SecretPrefix.Length)
        {
            throw new ArgumentException("The Emailit webhook secret is missing or not valid (it starts with whsec_).", nameof(secret));
        }

        _key = Encoding.UTF8.GetBytes(trimmed);
    }

    public string Provider => EmailitProvider.ProviderName;

    public WebhookOutcome Receive(WebhookRequest request) =>
        IsAuthentic(request) ? WebhookSupport.ReadEvents(request.Body, ToEvent) : WebhookOutcome.Unauthorized.Instance;

    /// <summary>HOK-130, HOK-131.</summary>
    private bool IsAuthentic(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("X-Emailit-Timestamp", out var timestamp) ||
            !request.Headers.TryGetValue("X-Emailit-Signature", out var signature))
        {
            return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            (request.Now - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() > Tolerance)
        {
            return false;
        }

        byte[] given;
        try
        {
            given = Convert.FromHexString(signature.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{timestamp}.{request.Body}"));
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    /// <summary>HOK-132, HOK-133.</summary>
    private DeliveryEvent? ToEvent(JsonElement root)
    {
        var kind = WebhookSupport.Text(root, "type") switch
        {
            "email.delivered" => DeliveryEventKind.Delivered,
            "email.attempted" => DeliveryEventKind.Deferred,
            "email.bounced" => DeliveryEventKind.HardBounce,
            "email.complained" => DeliveryEventKind.Complaint,
            "email.suppressed" or "email.rejected" or "email.held" => DeliveryEventKind.Blocked,
            "email.unsubscribed" => DeliveryEventKind.Unsubscribed,
            _ => (DeliveryEventKind?)null,
        };
        if (kind is null || EmailObject(root) is not { } email)
        {
            return null;
        }

        var at = WebhookSupport.Text(email, "updated_at") ?? WebhookSupport.Text(email, "created_at");
        return new DeliveryEvent(
            Provider,
            WebhookSupport.Id(WebhookSupport.Text(email, "id")),
            Recipient(email),
            kind.Value,
            WebhookSupport.NullIfBlank(WebhookSupport.Text(email, "smtp_response")),
            DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null);
    }

    /// <summary>The email the event is about: <c>data.object</c>, else the top-level <c>object</c>.</summary>
    private static JsonElement? EmailObject(JsonElement root)
    {
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("object", out var inner) && inner.ValueKind == JsonValueKind.Object)
        {
            return inner;
        }

        return root.TryGetProperty("object", out var top) && top.ValueKind == JsonValueKind.Object ? top : null;
    }

    private static string? Recipient(JsonElement email)
    {
        if (!email.TryGetProperty("to", out var to))
        {
            return null;
        }

        return to.ValueKind switch
        {
            JsonValueKind.String => WebhookSupport.NullIfBlank(to.GetString()),
            JsonValueKind.Array when to.GetArrayLength() > 0 && to[0].ValueKind == JsonValueKind.String => WebhookSupport.NullIfBlank(to[0].GetString()),
            _ => null,
        };
    }
}
