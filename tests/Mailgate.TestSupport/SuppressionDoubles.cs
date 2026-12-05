using Mailgate.Core.Suppression;

namespace Mailgate.TestSupport;

/// <summary>An in-memory suppression list. Thread-safe.</summary>
public sealed class InMemorySuppressionList : ISuppressionList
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

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}
