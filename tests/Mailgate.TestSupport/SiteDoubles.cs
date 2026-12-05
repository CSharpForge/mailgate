using Mailgate.Core.Sites;

namespace Mailgate.TestSupport;

/// <summary>A site store that keeps sites in a list. Thread-safe. Tests can change it directly, like the admin interface will.</summary>
public sealed class InMemorySiteStore : ISiteStore
{
    private readonly object _gate = new();
    private readonly List<SiteRecord> _sites = [];

    public Task<IReadOnlyList<SiteRecord>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<SiteRecord>>(_sites.ToList());
        }
    }

    public Task<int> ImportIfEmptyAsync(IReadOnlyList<SiteRecord> sites, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_sites.Count > 0)
            {
                return Task.FromResult(0);
            }

            _sites.AddRange(sites);
            return Task.FromResult(sites.Count);
        }
    }

    /// <summary>Adds or replaces a site by id (what a later admin edit does).</summary>
    public void Put(SiteRecord site)
    {
        lock (_gate)
        {
            _sites.RemoveAll(s => string.Equals(s.Id, site.Id, StringComparison.OrdinalIgnoreCase));
            _sites.Add(site);
        }
    }

    public void Disable(string id)
    {
        lock (_gate)
        {
            var index = _sites.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            _sites[index] = _sites[index] with { Enabled = false };
        }
    }
}
