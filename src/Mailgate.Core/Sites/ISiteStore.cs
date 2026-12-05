namespace Mailgate.Core.Sites;

/// <summary>Where the sites are kept. Sites are never deleted, only disabled, because messages refer to their ids.</summary>
public interface ISiteStore
{
    Task<IReadOnlyList<SiteRecord>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores the given sites only when the store holds none, all or nothing, and says how many were stored (0 when it already
    /// held sites). Two calls at the same moment never both store.
    /// </summary>
    Task<int> ImportIfEmptyAsync(IReadOnlyList<SiteRecord> sites, CancellationToken ct = default);
}
