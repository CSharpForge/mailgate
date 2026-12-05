using Mailgate.Core.Delivery;

namespace Mailgate.Core.Suppression;

public enum SuppressionReason
{
    HardBounce,
    InvalidAddress,
    Complaint,
    Unsubscribe,
    Manual,
}

public sealed record SuppressionEntry(string Address, SuppressionReason Reason, string? Source, DateTimeOffset CreatedAt);

/// <summary>Addresses that must never be mailed. Shared by all sites.</summary>
public interface ISuppressionList
{
    /// <summary>The entry for the address, or null when it may be mailed.</summary>
    Task<SuppressionEntry?> FindAsync(string address, CancellationToken ct = default);

    /// <summary>Adds the address. If it is already listed the existing entry is kept.</summary>
    Task AddAsync(string address, SuppressionReason reason, string? source, DateTimeOffset at, CancellationToken ct = default);
}

public sealed record SuppressionPage(IReadOnlyList<SuppressionEntry> Entries, int Total);

/// <summary>The list as the admin interface works with it: browse, search and remove. The dispatcher and webhooks need only <see cref="ISuppressionList"/>.</summary>
public interface ISuppressionStore : ISuppressionList
{
    /// <summary>Newest first. <paramref name="search"/> keeps the addresses that contain the text, ignoring case; null or blank keeps all.</summary>
    Task<SuppressionPage> ListAsync(string? search, int skip, int take, CancellationToken ct = default);

    /// <summary>Removes the address. False when it was not listed.</summary>
    Task<bool> RemoveAsync(string address, CancellationToken ct = default);
}

public static class SuppressionAddress
{
    /// <summary>The one form used to store and compare addresses: trimmed and lower-case. Nothing else is rewritten.</summary>
    public static string? Normalize(string? address)
    {
        var trimmed = address?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.ToLowerInvariant();
    }
}

/// <summary>Decides which provider reports put an address on the list.</summary>
public static class SuppressionPolicy
{
    public static SuppressionReason? ReasonFor(DeliveryEventKind kind) => kind switch
    {
        DeliveryEventKind.HardBounce => SuppressionReason.HardBounce,
        DeliveryEventKind.InvalidAddress => SuppressionReason.InvalidAddress,
        DeliveryEventKind.Complaint => SuppressionReason.Complaint,
        DeliveryEventKind.Unsubscribed => SuppressionReason.Unsubscribe,

        // A provider's own block, a temporary problem or a successful delivery says nothing permanent about the address.
        DeliveryEventKind.Blocked => null,
        DeliveryEventKind.SoftBounce => null,
        DeliveryEventKind.Deferred => null,
        DeliveryEventKind.Delivered => null,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown delivery event kind."),
    };
}
