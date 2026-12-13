using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Secrets;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Dns;

/// <summary>
/// The Cloudflare API token in the Settings table, encrypted with the secrets key like provider credentials (domains.md DOM-013,
/// provider-setup.md PRV-012). A token that cannot be decrypted reads as no token.
/// </summary>
public sealed class SqlDnsSettings(IDbContextFactory<MailgateDbContext> factory, SecretBox secrets) : IDnsSettings
{
    public const string TokenSetting = "Dns.Cloudflare.Token";

    private const string Context = "dns:cloudflare";

    public async Task<string?> GetTokenAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var stored = await ctx.Settings.AsNoTracking().Where(s => s.Name == TokenSetting).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return secrets.TryUnprotect(stored, Context, out var token) ? token : null;
    }

    public async Task SetTokenAsync(string? token, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.Settings.FirstOrDefaultAsync(s => s.Name == TokenSetting, ct);
        if (token is null)
        {
            if (row is not null)
            {
                ctx.Settings.Remove(row);
            }
        }
        else if (row is null)
        {
            ctx.Settings.Add(new SettingRow { Name = TokenSetting, Value = secrets.Protect(token, Context) });
        }
        else
        {
            row.Value = secrets.Protect(token, Context);
        }

        await ctx.SaveChangesAsync(ct);
    }
}
