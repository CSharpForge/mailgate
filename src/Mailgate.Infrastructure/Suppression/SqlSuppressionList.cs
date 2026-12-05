using Mailgate.Core.Suppression;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Suppression;

/// <summary>SQL Server suppression list. Adding is a single atomic insert-if-missing, so concurrent webhooks cannot conflict.</summary>
public sealed class SqlSuppressionList(IDbContextFactory<MailgateDbContext> factory) : ISuppressionStore
{
    public async Task<SuppressionEntry?> FindAsync(string address, CancellationToken ct = default)
    {
        var key = SuppressionAddress.Normalize(address);
        if (key is null)
        {
            return null;
        }

        await using var ctx = factory.CreateDbContext();
        var record = await ctx.Suppressions.AsNoTracking().SingleOrDefaultAsync(s => s.Address == key, ct);
        return record is null ? null : new SuppressionEntry(record.Address, record.Reason, record.Source, record.CreatedAt);
    }

    public async Task AddAsync(string address, SuppressionReason reason, string? source, DateTimeOffset at, CancellationToken ct = default)
    {
        var key = SuppressionAddress.Normalize(address) ?? throw new ArgumentException("The address is blank.", nameof(address));
        var reasonText = reason.ToString();
        var shortSource = source is { Length: > 64 } ? source[..64] : source;

        await using var ctx = factory.CreateDbContext();
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            MERGE Suppressions WITH (HOLDLOCK) AS target
            USING (SELECT {key} AS Address) AS source ON target.Address = source.Address
            WHEN NOT MATCHED THEN INSERT (Address, Reason, Source, CreatedAt) VALUES (source.Address, {reasonText}, {shortSource}, {at});
            """, ct);
    }

    public async Task<SuppressionPage> ListAsync(string? search, int skip, int take, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var entries = ctx.Suppressions.AsNoTracking().AsQueryable();
        if (SuppressionAddress.Normalize(search) is { } needle)
        {
            // Addresses are stored lower-case. Contains is sent as a parameter with wildcard characters escaped, so % and _ are plain characters.
            entries = entries.Where(s => s.Address.Contains(needle));
        }

        var total = await entries.CountAsync(ct);
        var rows = await entries.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Address).Skip(skip).Take(take).ToListAsync(ct);
        return new SuppressionPage(rows.Select(r => new SuppressionEntry(r.Address, r.Reason, r.Source, r.CreatedAt)).ToList(), total);
    }

    public async Task<bool> RemoveAsync(string address, CancellationToken ct = default)
    {
        var key = SuppressionAddress.Normalize(address);
        if (key is null)
        {
            return false;
        }

        await using var ctx = factory.CreateDbContext();
        return await ctx.Suppressions.Where(s => s.Address == key).ExecuteDeleteAsync(ct) > 0;
    }
}
