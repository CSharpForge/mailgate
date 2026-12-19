using System.Text.Json;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Dns;

/// <summary>Each domain's last health result (domains.md DOM-023) in the DomainHealthReports table, its findings as JSON.</summary>
public sealed class SqlDomainHealthStore(IDbContextFactory<MailgateDbContext> factory) : IDomainHealthStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<DomainHealthReport?> GetAsync(string domain, CancellationToken ct = default)
    {
        var key = domain.Trim().ToLowerInvariant();
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.DomainHealthReports.AsNoTracking().FirstOrDefaultAsync(r => r.Domain == key, ct);
        return row is null ? null : ToReport(row);
    }

    public async Task<IReadOnlyList<DomainHealthReport>> ListAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.DomainHealthReports.AsNoTracking().OrderBy(r => r.Domain).ToListAsync(ct);
        return rows.Select(ToReport).ToList();
    }

    public async Task SaveAsync(DomainHealthReport report, CancellationToken ct = default)
    {
        var key = report.Domain.Trim().ToLowerInvariant();
        var findings = JsonSerializer.Serialize(report.Findings.Select(f => new FindingJson(f.Code, f.Severity, f.Text)), Json);
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.DomainHealthReports.FirstOrDefaultAsync(r => r.Domain == key, ct);
        if (row is null)
        {
            ctx.DomainHealthReports.Add(new DomainHealthRow { Domain = key, CheckedAt = report.CheckedAt, Findings = findings });
        }
        else
        {
            row.CheckedAt = report.CheckedAt;
            row.Findings = findings;
        }

        await ctx.SaveChangesAsync(ct);
    }

    private static DomainHealthReport ToReport(DomainHealthRow row)
    {
        var findings = JsonSerializer.Deserialize<List<FindingJson>>(row.Findings, Json) ?? [];
        return new DomainHealthReport(row.Domain, row.CheckedAt, findings.Select(f => new DomainFinding(f.Code, f.Severity, f.Text)).ToList());
    }

    private sealed record FindingJson(string Code, FindingSeverity Severity, string Text);
}
