using Mailgate.Core.Suppression;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Suppression;

/// <summary>SQL Server suppression list. Adding is a single atomic insert-if-missing, so concurrent webhooks cannot conflict.</summary>
public sealed class SqlSuppressionList(IDbContextFactory<MailgateDbContext> factory) : ISuppressionList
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
}
