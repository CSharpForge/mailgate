using Mailgate.Core.Rotation;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Rotation;

/// <summary>SQL Server usage store. Counts are updated with a single atomic upsert so concurrent sends are never lost.</summary>
public sealed class SqlUsageStore(IDbContextFactory<MailgateDbContext> factory) : IUsageStore
{
    public async Task<int> GetCountAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        return await ctx.ProviderUsage
            .Where(u => u.Provider == provider && u.WindowStart == windowStart)
            .Select(u => u.Used)
            .SingleOrDefaultAsync(ct);
    }

    public Task IncrementAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default) =>
        IncrementByAsync(provider, windowStart, 1, ct);

    /// <summary>One atomic MERGE, so concurrent sends lose no count (ROT-012, ROT-018).</summary>
    public async Task IncrementByAsync(string provider, DateTimeOffset windowStart, int count, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        await using var ctx = factory.CreateDbContext();
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            MERGE ProviderUsage WITH (HOLDLOCK) AS target
            USING (SELECT {provider} AS Provider, {windowStart} AS WindowStart) AS source
               ON target.Provider = source.Provider AND target.WindowStart = source.WindowStart
            WHEN MATCHED THEN UPDATE SET Used = target.Used + {count}
            WHEN NOT MATCHED THEN INSERT (Provider, WindowStart, Used) VALUES (source.Provider, source.WindowStart, {count});
            """, ct);
    }

    public async Task<DateTimeOffset?> GetExhaustedUntilAsync(string provider, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        return await ctx.ProviderExhaustions
            .Where(e => e.Provider == provider)
            .Select(e => (DateTimeOffset?)e.Until)
            .SingleOrDefaultAsync(ct);
    }

    public async Task SetExhaustedUntilAsync(string provider, DateTimeOffset until, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            MERGE ProviderExhaustions WITH (HOLDLOCK) AS target
            USING (SELECT {provider} AS Provider) AS source ON target.Provider = source.Provider
            WHEN MATCHED THEN UPDATE SET Until = {until}
            WHEN NOT MATCHED THEN INSERT (Provider, Until) VALUES (source.Provider, {until});
            """, ct);
    }
}
