using Mailgate.Core.Alerts;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Secrets;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Alerts;

/// <summary>Alert channels in the database, each target encrypted with the secrets key (alerts.md ALR-012).</summary>
public sealed class SqlAlertChannelStore(IDbContextFactory<MailgateDbContext> factory, SecretBox secrets, TimeProvider time) : IAlertChannelStore
{
    public async Task<IReadOnlyList<AlertChannel>> ListAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.AlertChannels.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
        return rows.Select(r => secrets.TryUnprotect(r.Target, Context(r.Type), out var target)
                ? new AlertChannel(r.Id, r.Type, r.Name, r.Enabled, target)
                : new AlertChannel(r.Id, r.Type, r.Name, r.Enabled, null, Readable: false))
            .ToList();
    }

    public async Task<int?> AddAsync(AlertChannelSettings channel, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        if (await NameTakenAsync(ctx, channel.Name, exceptId: null, ct))
        {
            return null;
        }

        var now = time.GetUtcNow();
        var row = new AlertChannelRow
        {
            Type = channel.Type,
            Name = channel.Name,
            Enabled = channel.Enabled,
            Target = secrets.Protect(channel.Target, Context(channel.Type)),
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.AlertChannels.Add(row);
        await ctx.SaveChangesAsync(ct);
        return row.Id;
    }

    public async Task<bool> UpdateAsync(int id, AlertChannelSettings channel, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.AlertChannels.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null || await NameTakenAsync(ctx, channel.Name, exceptId: id, ct))
        {
            return false;
        }

        row.Type = channel.Type;
        row.Name = channel.Name;
        row.Enabled = channel.Enabled;
        row.Target = secrets.Protect(channel.Target, Context(channel.Type));
        row.UpdatedAt = time.GetUtcNow();
        await ctx.SaveChangesAsync(ct);
        return true;
    }

    public async Task RemoveAsync(int id, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        await ctx.AlertChannels.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
    }

    private static string Context(string type) => "alert-channel:" + type.ToLowerInvariant();

    private static async Task<bool> NameTakenAsync(MailgateDbContext ctx, string name, int? exceptId, CancellationToken ct) =>
        (await ctx.AlertChannels.AsNoTracking().Where(c => exceptId == null || c.Id != exceptId).Select(c => c.Name).ToListAsync(ct))
            .Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
}
