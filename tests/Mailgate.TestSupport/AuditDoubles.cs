using Mailgate.Core.Admin;

namespace Mailgate.TestSupport;

/// <summary>An audit log that keeps entries in a list. Thread-safe.</summary>
public sealed class InMemoryAuditLog : IAuditLog
{
    private readonly object _gate = new();
    private readonly List<AuditEntry> _entries = [];

    /// <summary>Oldest first, as written.</summary>
    public IReadOnlyList<AuditEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToList();
            }
        }
    }

    public Task AppendAsync(AuditEntry entry, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AuditEntry>> ListAsync(int skip, int take, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<AuditEntry>>(Enumerable.Reverse(_entries).Skip(skip).Take(take).ToList());
        }
    }

    public Task<int> CountAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_entries.Count);
        }
    }
}
