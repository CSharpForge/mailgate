using Mailgate.Core.Sites;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Sites;

/// <summary>SQL Server site store. Key hashes are stored in lower case; ids and key hashes are unique in the database.</summary>
public sealed class SqlSiteStore(IDbContextFactory<MailgateDbContext> factory) : ISiteStore
{
    private const char NetworkSeparator = ',';

    public async Task<IReadOnlyList<SiteRecord>> ListAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.Sites.AsNoTracking().OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(ct);
        return rows.Select(ToRecord).ToList();
    }

    public async Task<int> ImportIfEmptyAsync(IReadOnlyList<SiteRecord> sites, CancellationToken ct = default)
    {
        if (sites.Count == 0)
        {
            return 0;
        }

        await using var ctx = factory.CreateDbContext();
        await using var transaction = await ctx.Database.BeginTransactionAsync(ct);

        // An exclusive lock on the table first, so a second import waits here and then finds the table no longer empty.
        await ctx.Database.ExecuteSqlRawAsync("SELECT TOP (1) 1 FROM Sites WITH (TABLOCKX, HOLDLOCK)", ct);
        if (await ctx.Sites.AnyAsync(ct))
        {
            return 0;
        }

        ctx.Sites.AddRange(sites.Select(ToRow));
        await ctx.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return sites.Count;
    }

    private static SiteRow ToRow(SiteRecord site) => new()
    {
        Id = site.Id,
        DisplayName = site.DisplayName,
        ReplyTo = site.ReplyTo,
        ApiKeySha256 = site.ApiKeySha256.ToLowerInvariant(),
        RatePerMinute = site.RatePerMinute,
        AllowedNetworks = string.Join(NetworkSeparator, site.AllowedNetworks),
        Enabled = site.Enabled,
        CreatedAt = site.CreatedAt,
        KeyCreatedAt = site.KeyCreatedAt,
    };

    private static SiteRecord ToRecord(SiteRow row) => new(
        row.Id,
        row.DisplayName,
        row.ReplyTo,
        row.ApiKeySha256,
        row.RatePerMinute,
        row.AllowedNetworks.Length == 0
            ? []
            : row.AllowedNetworks.Split(NetworkSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        row.Enabled,
        row.CreatedAt,
        row.KeyCreatedAt);
}
