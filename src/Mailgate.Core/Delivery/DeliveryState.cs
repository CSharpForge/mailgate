namespace Mailgate.Core.Delivery;

/// <summary>What a provider reported happened to a message after it accepted it. Higher values are more serious or final.</summary>
public enum DeliveryState
{
    Deferred = 1,
    SoftBounced = 2,
    Delivered = 3,
    Blocked = 4,
    HardBounced = 5,
    Complained = 6,
    Unsubscribed = 7,
}

public static class DeliveryStates
{
    /// <summary>A new state replaces the current one unless it is lower (events can arrive late or out of order).</summary>
    public static bool Supersedes(DeliveryState incoming, DeliveryState? current) =>
        current is null || incoming >= current;
}

public enum DeliveryApplyResult
{
    /// <summary>No message has that provider message id.</summary>
    NotFound,

    Applied,

    /// <summary>The message exists but already had a higher state.</summary>
    Ignored,
}

/// <summary>Applies a provider's delivery report to the message it is about.</summary>
public interface IDeliveryStore
{
    Task<DeliveryApplyResult> ApplyAsync(
        string provider,
        string providerMessageId,
        DeliveryState state,
        string? detail,
        DateTimeOffset at,
        CancellationToken ct = default);
}
