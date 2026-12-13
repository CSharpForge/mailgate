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

    public async Task<SiteAddResult> AddAsync(SiteRecord site, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        await using var transaction = await ctx.Database.BeginTransactionAsync(ct);

        // Compared here rather than by the database, so letter case never depends on the server's collation.
        await ctx.Database.ExecuteSqlRawAsync("SELECT TOP (1) 1 FROM Sites WITH (TABLOCKX, HOLDLOCK)", ct);
        var existing = await ctx.Sites.AsNoTracking().Select(s => new { s.Id, s.ApiKeySha256 }).ToListAsync(ct);
        if (existing.Any(s => string.Equals(s.Id, site.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return SiteAddResult.IdTaken;
        }

        if (existing.Any(s => string.Equals(s.ApiKeySha256, site.ApiKeySha256, StringComparison.OrdinalIgnoreCase)))
        {
            return SiteAddResult.KeyTaken;
        }

        ctx.Sites.Add(ToRow(site));
        await ctx.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return SiteAddResult.Added;
    }

    public Task<bool> UpdateAsync(
        string id,
        string displayName,
        string? replyTo,
        int ratePerMinute,
        IReadOnlyList<string> allowedNetworks,
        string? fromAddress = null,
        CancellationToken ct = default) =>
        ChangeAsync(id, row =>
        {
            row.DisplayName = displayName;
            row.ReplyTo = replyTo;
            row.FromAddress = fromAddress;
            row.RatePerMinute = ratePerMinute;
            row.AllowedNetworks = string.Join(NetworkSeparator, allowedNetworks);
        }, ct);

    public Task<bool> SetKeyHashAsync(string id, string apiKeySha256, DateTimeOffset at, CancellationToken ct = default) =>
        ChangeAsync(id, row =>
        {
            row.ApiKeySha256 = apiKeySha256.ToLowerInvariant();
            row.KeyCreatedAt = at;
        }, ct);

    public Task<bool> SetEnabledAsync(string id, bool enabled, CancellationToken ct = default) => ChangeAsync(id, row => row.Enabled = enabled, ct);

    private async Task<bool> ChangeAsync(string id, Action<SiteRow> change, CancellationToken ct)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.Sites.ToListAsync(ct);
        var row = rows.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return false;
        }

        change(row);
        await ctx.SaveChangesAsync(ct);
        return true;
    }

    private static SiteRow ToRow(SiteRecord site) => new()
    {
        Id = site.Id,
        DisplayName = site.DisplayName,
        ReplyTo = site.ReplyTo,
        FromAddress = site.FromAddress,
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
        row.KeyCreatedAt,
        row.FromAddress);
}
