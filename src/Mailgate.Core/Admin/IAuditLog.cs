namespace Mailgate.Core.Admin;

/// <summary>An append-only record of what happened in the admin interface. Nothing can edit or delete an entry.</summary>
public interface IAuditLog
{
    Task AppendAsync(AuditEntry entry, CancellationToken ct = default);

    /// <summary>Newest first. Entries written at the same moment keep the order they were written in, newest first.</summary>
    Task<IReadOnlyList<AuditEntry>> ListAsync(int skip, int take, CancellationToken ct = default);

    Task<int> CountAsync(CancellationToken ct = default);
}
