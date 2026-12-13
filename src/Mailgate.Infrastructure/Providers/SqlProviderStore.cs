using System.Text.Json;
using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Secrets;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Providers;

/// <summary>
/// SQL Server provider store (docs/specs/provider-setup.md). A provider's values and its webhook secret are stored only encrypted by
/// <see cref="SecretBox"/>, with the provider's name bound to them (PRV-012). A row that does not decrypt is returned as unreadable (PRV-014).
/// The From address is a plain setting (it is not a secret). Usage counts live in their own tables and are never touched here (PRV-009).
/// </summary>
public sealed class SqlProviderStore(IDbContextFactory<MailgateDbContext> factory, SecretBox secrets, TimeProvider time) : IProviderStore
{
    public const string SenderSetting = "Sender.Address";

    public async Task<IReadOnlyList<StoredProvider>> ListAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.Providers.AsNoTracking().OrderBy(p => p.Position).ThenBy(p => p.Name).ToListAsync(ct);
        return rows.Select((row, index) => ToStored(row, index)).ToList();
    }

    public async Task<bool> AddAsync(ProviderSettings provider, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        await using var transaction = await ctx.Database.BeginTransactionAsync(ct);
        await ctx.Database.ExecuteSqlRawAsync("SELECT TOP (1) 1 FROM Providers WITH (TABLOCKX, HOLDLOCK)", ct);

        // Compared here rather than by the database, so letter case never depends on the server's collation.
        var existing = await ctx.Providers.AsNoTracking().Select(p => new { p.Name, p.Position }).ToListAsync(ct);
        if (existing.Any(p => string.Equals(p.Name, provider.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var now = time.GetUtcNow();
        var row = new ProviderRow
        {
            Name = provider.Name,
            Position = existing.Count == 0 ? 0 : existing.Max(p => p.Position) + 1,
            CreatedAt = now,
        };
        Fill(row, provider, now);
        ctx.Providers.Add(row);
        await ctx.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task UpdateAsync(ProviderSettings provider, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await FindAsync(ctx, provider.Name, ct)
            ?? throw new InvalidOperationException($"Provider '{provider.Name}' is not stored.");
        Fill(row, provider, time.GetUtcNow());
        await ctx.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(string name, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await FindAsync(ctx, name, ct);
        if (row is not null)
        {
            ctx.Providers.Remove(row);
            await ctx.SaveChangesAsync(ct);
        }
    }

    public async Task SetOrderAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.Providers.ToListAsync(ct);
        foreach (var row in rows)
        {
            var index = names.ToList().FindIndex(n => string.Equals(n, row.Name, StringComparison.OrdinalIgnoreCase));
            row.Position = index < 0 ? names.Count + row.Position : index;
        }

        await ctx.SaveChangesAsync(ct);
    }

    public async Task<string?> GetSenderAddressAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        return await ctx.Settings.AsNoTracking().Where(s => s.Name == SenderSetting).Select(s => s.Value).FirstOrDefaultAsync(ct);
    }

    public async Task SetSenderAddressAsync(string address, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.Settings.FirstOrDefaultAsync(s => s.Name == SenderSetting, ct);
        if (row is null)
        {
            ctx.Settings.Add(new SettingRow { Name = SenderSetting, Value = address });
        }
        else
        {
            row.Value = address;
        }

        await ctx.SaveChangesAsync(ct);
    }

    private static async Task<ProviderRow?> FindAsync(MailgateDbContext ctx, string name, CancellationToken ct) =>
        (await ctx.Providers.ToListAsync(ct)).FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private void Fill(ProviderRow row, ProviderSettings provider, DateTimeOffset now)
    {
        row.Limit = provider.Quota.Limit;
        row.Window = provider.Quota.Window.ToString();
        row.Secrets = secrets.Protect(JsonSerializer.Serialize(provider.Values), ValuesContext(row.Name));
        row.WebhookSecret = provider.WebhookSecret is null ? null : secrets.Protect(provider.WebhookSecret, WebhookContext(row.Name));
        row.Domains = provider.Domains is { Count: > 0 } domains ? string.Join(DomainSeparator, domains) : null;
        row.UpdatedAt = now;
    }

    private StoredProvider ToStored(ProviderRow row, int index)
    {
        var quota = new QuotaPolicy(row.Limit, Enum.Parse<QuotaWindow>(row.Window));
        if (!secrets.TryUnprotect(row.Secrets, ValuesContext(row.Name), out var json))
        {
            return new StoredProvider(row.Name, index, quota, null, null, Readable: false, DomainsOf(row));
        }

        Dictionary<string, string>? values;
        try
        {
            values = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        }
        catch (JsonException)
        {
            values = null;
        }

        string? webhookSecret = null;
        if (values is null || (row.WebhookSecret is not null && !secrets.TryUnprotect(row.WebhookSecret, WebhookContext(row.Name), out webhookSecret!)))
        {
            return new StoredProvider(row.Name, index, quota, null, null, Readable: false, DomainsOf(row));
        }

        return new StoredProvider(row.Name, index, quota, values, webhookSecret, Readable: true, DomainsOf(row));
    }

    private static string ValuesContext(string name) => "provider:" + name.ToLowerInvariant() + ":values";

    private static string WebhookContext(string name) => "provider:" + name.ToLowerInvariant() + ":webhook";

    private const char DomainSeparator = ',';

    private static IReadOnlyList<string> DomainsOf(ProviderRow row) =>
        string.IsNullOrEmpty(row.Domains)
            ? []
            : row.Domains.Split(DomainSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
