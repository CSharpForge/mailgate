using Mailgate.Core.Suppression;

namespace Mailgate.TestSupport;

/// <summary>An in-memory suppression list. Thread-safe.</summary>
public sealed class InMemorySuppressionList : ISuppressionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SuppressionEntry> _entries = new();

    public Task<SuppressionEntry?> FindAsync(string address, CancellationToken ct = default)
    {
        var key = SuppressionAddress.Normalize(address);
        lock (_gate)
        {
            return Task.FromResult(key is not null && _entries.TryGetValue(key, out var entry) ? entry : null);
        }
    }

    public Task AddAsync(string address, SuppressionReason reason, string? source, DateTimeOffset at, CancellationToken ct = default)
    {
        var key = SuppressionAddress.Normalize(address) ?? throw new ArgumentException("The address is blank.", nameof(address));
        lock (_gate)
        {
            _entries.TryAdd(key, new SuppressionEntry(key, reason, source, at));
        }

        return Task.CompletedTask;
    }

    public Task<SuppressionPage> ListAsync(string? search, int skip, int take, CancellationToken ct = default)
    {
        var needle = SuppressionAddress.Normalize(search);
        lock (_gate)
        {
            var matching = _entries.Values
                .Where(e => needle is null || e.Address.Contains(needle, StringComparison.Ordinal))
                .OrderByDescending(e => e.CreatedAt)
                .ThenBy(e => e.Address, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(new SuppressionPage(matching.Skip(skip).Take(take).ToList(), matching.Count));
        }
    }

    public Task<bool> RemoveAsync(string address, CancellationToken ct = default)
    {
        var key = SuppressionAddress.Normalize(address);
        lock (_gate)
        {
            return Task.FromResult(key is not null && _entries.Remove(key));
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}
