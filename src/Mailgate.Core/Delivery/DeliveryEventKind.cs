namespace Mailgate.Core.Delivery;

/// <summary>What a provider's webhook says happened, in mailgate's own words (each provider names these differently).</summary>
public enum DeliveryEventKind
{
    Delivered,
    Deferred,
    SoftBounce,
    HardBounce,

    /// <summary>The provider says the address cannot receive mail at all.</summary>
    InvalidAddress,

    /// <summary>The provider refused to send (for example its own block list). Other providers may still deliver.</summary>
    Blocked,

    Complaint,
    Unsubscribed,
}

public static class DeliveryEventKinds
{
    public static DeliveryState ToState(this DeliveryEventKind kind) => kind switch
    {
        DeliveryEventKind.Delivered => DeliveryState.Delivered,
        DeliveryEventKind.Deferred => DeliveryState.Deferred,
        DeliveryEventKind.SoftBounce => DeliveryState.SoftBounced,
        DeliveryEventKind.HardBounce => DeliveryState.HardBounced,
        DeliveryEventKind.InvalidAddress => DeliveryState.HardBounced,
        DeliveryEventKind.Blocked => DeliveryState.Blocked,
        DeliveryEventKind.Complaint => DeliveryState.Complained,
        DeliveryEventKind.Unsubscribed => DeliveryState.Unsubscribed,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown delivery event kind."),
    };
}
