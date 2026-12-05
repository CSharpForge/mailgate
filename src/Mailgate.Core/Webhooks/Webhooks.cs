using Mailgate.Core.Delivery;

namespace Mailgate.Core.Webhooks;

/// <summary>One thing a provider reported about one message, in mailgate's own terms.</summary>
public sealed record DeliveryEvent(
    string Provider,
    string? ProviderMessageId,
    string? Email,
    DeliveryEventKind Kind,
    string? Detail,
    DateTimeOffset? OccurredAt);

/// <summary>An incoming webhook call as the receivers see it. Header names are compared without regard to case.</summary>
public sealed record WebhookRequest(IReadOnlyDictionary<string, string> Headers, string Body, DateTimeOffset Now);

public abstract record WebhookOutcome
{
    /// <summary>The call did not come from the provider (bad or missing secret or signature).</summary>
    public sealed record Unauthorized : WebhookOutcome
    {
        public static Unauthorized Instance { get; } = new();
    }

    /// <summary>The call is genuine but its body cannot be understood.</summary>
    public sealed record Malformed : WebhookOutcome
    {
        public static Malformed Instance { get; } = new();
    }

    /// <summary>The call is genuine. Items may be empty when every event in it is of a kind mailgate ignores.</summary>
    public sealed record Events(IReadOnlyList<DeliveryEvent> Items) : WebhookOutcome;
}

/// <summary>Checks and reads one provider's webhook calls.</summary>
public interface IWebhookReceiver
{
    /// <summary>The provider's name as used in the rotation list and in the URL.</summary>
    string Provider { get; }

    WebhookOutcome Receive(WebhookRequest request);
}
