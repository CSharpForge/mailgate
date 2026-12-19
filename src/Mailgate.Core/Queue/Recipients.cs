using Mailgate.Core.Delivery;

namespace Mailgate.Core.Queue;

public enum RecipientKind
{
    To,
    Cc,
    Bcc,
}

/// <summary>One address of a message and how it receives it (send-api.md API-017).</summary>
public sealed record Recipient(string Address, RecipientKind Kind);

/// <summary>A file sent with a message (send-api.md API-018). <see cref="Content"/> is the decoded bytes.</summary>
public sealed record EmailAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>
/// One recipient of a queued message (queue.md QUE-033): its position in the request, whether it was left out as suppressed
/// (suppression.md SUP-008), and its own provider id and delivery state (delivery.md DLV-009).
/// </summary>
public sealed class MessageRecipient
{
    private MessageRecipient()
    {
        Address = string.Empty;
    }

    public MessageRecipient(int position, string address, RecipientKind kind, bool suppressed = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        Position = position;
        Address = address;
        Kind = kind;
        Suppressed = suppressed;
    }

    public int Position { get; private set; }

    public string Address { get; private set; }

    public RecipientKind Kind { get; private set; }

    /// <summary>Left out of the message because the address is suppressed.</summary>
    public bool Suppressed { get; private set; }

    public string? ProviderMessageId { get; private set; }

    public DeliveryState? Delivery { get; private set; }

    public string? DeliveryDetail { get; private set; }

    public DateTimeOffset? DeliveryUpdatedAt { get; private set; }

    public void MarkSuppressed() => Suppressed = true;

    public void SetProviderMessageId(string? id) => ProviderMessageId = ProviderMessageIds.Normalize(id);

    /// <summary>Records a report unless it would lower the current state (DLV-003). Returns whether it was applied.</summary>
    public bool ApplyDelivery(DeliveryState state, string? detail, DateTimeOffset at)
    {
        if (!DeliveryStates.Supersedes(state, Delivery))
        {
            return false;
        }

        Delivery = state;
        DeliveryDetail = detail is { Length: > QueuedMessage.MaxDeliveryDetail } ? detail[..QueuedMessage.MaxDeliveryDetail] : detail;
        DeliveryUpdatedAt = at;
        return true;
    }
}
