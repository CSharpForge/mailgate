namespace Mailgate.Core.Sites;

public enum SiteAddResult
{
    Added,
    IdTaken,
    KeyTaken,
}

/// <summary>Where the sites are kept. Sites are never deleted, only disabled, because messages refer to their ids.</summary>
public interface ISiteStore
{
    Task<IReadOnlyList<SiteRecord>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores the given sites only when the store holds none, all or nothing, and says how many were stored (0 when it already
    /// held sites). Two calls at the same moment never both store.
    /// </summary>
    Task<int> ImportIfEmptyAsync(IReadOnlyList<SiteRecord> sites, CancellationToken ct = default);

    /// <summary>Adds one site. Ids (in any letter case) and key hashes are unique, also across disabled sites; a taken one stores nothing.</summary>
    Task<SiteAddResult> AddAsync(SiteRecord site, CancellationToken ct = default);

    /// <summary>Changes the settings of a site (never its id, key or enabled state). False when there is no such site.</summary>
    Task<bool> UpdateAsync(
        string id,
        string displayName,
        string? replyTo,
        int ratePerMinute,
        IReadOnlyList<string> allowedNetworks,
        string? fromAddress = null,
        CancellationToken ct = default);

    /// <summary>Replaces the key hash of a site and records when. False when there is no such site.</summary>
    Task<bool> SetKeyHashAsync(string id, string apiKeySha256, DateTimeOffset at, CancellationToken ct = default);

    /// <summary>Enables or disables a site. False when there is no such site.</summary>
    Task<bool> SetEnabledAsync(string id, bool enabled, CancellationToken ct = default);
}
