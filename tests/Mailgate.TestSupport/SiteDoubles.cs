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

    public Task<SiteAddResult> AddAsync(SiteRecord site, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_sites.Any(s => string.Equals(s.Id, site.Id, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(SiteAddResult.IdTaken);
            }

            if (_sites.Any(s => string.Equals(s.ApiKeySha256, site.ApiKeySha256, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(SiteAddResult.KeyTaken);
            }

            _sites.Add(site);
            return Task.FromResult(SiteAddResult.Added);
        }
    }

    public Task<bool> UpdateAsync(
        string id,
        string displayName,
        string? replyTo,
        int ratePerMinute,
        IReadOnlyList<string> allowedNetworks,
        string? fromAddress = null,
        CancellationToken ct = default) =>
        Change(id, s => s with
        {
            DisplayName = displayName, ReplyTo = replyTo, RatePerMinute = ratePerMinute, AllowedNetworks = allowedNetworks, FromAddress = fromAddress,
        });

    public Task<bool> SetKeyHashAsync(string id, string apiKeySha256, DateTimeOffset at, CancellationToken ct = default) =>
        Change(id, s => s with { ApiKeySha256 = apiKeySha256, KeyCreatedAt = at });

    public Task<bool> SetEnabledAsync(string id, bool enabled, CancellationToken ct = default) => Change(id, s => s with { Enabled = enabled });

    private Task<bool> Change(string id, Func<SiteRecord, SiteRecord> change)
    {
        lock (_gate)
        {
            var index = _sites.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            _sites[index] = change(_sites[index]);
            return Task.FromResult(true);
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
