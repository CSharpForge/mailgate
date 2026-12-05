using Mailgate.Core.Admin;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Audit;

/// <summary>SQL Server audit log. Only ever appends; there is no update or delete.</summary>
public sealed class SqlAuditLog(IDbContextFactory<MailgateDbContext> factory) : IAuditLog
{
    public async Task AppendAsync(AuditEntry entry, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        ctx.AuditEntries.Add(new AuditRow { At = entry.At, Action = entry.Action, Target = entry.Target, Address = entry.Address });
        await ctx.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAsync(int skip, int take, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.AuditEntries.AsNoTracking().OrderByDescending(a => a.Id).Skip(skip).Take(take).ToListAsync(ct);
        return rows.Select(r => new AuditEntry(r.At, r.Action, r.Target, r.Address)).ToList();
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        return await ctx.AuditEntries.CountAsync(ct);
    }
}
