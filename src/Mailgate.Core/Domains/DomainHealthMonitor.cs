using Mailgate.Core.Admin;
using Mailgate.Core.Alerts;

namespace Mailgate.Core.Domains;

/// <summary>
/// Runs the health check (domains.md DOM-023 to DOM-025): for every known domain on a timer, or for one domain when the owner asks. Each
/// result replaces the domain's previous one, and a Warning or Error that the previous result did not have (at that severity or worse)
/// raises an alert (ALR-015).
/// </summary>
public sealed class DomainHealthMonitor(
    DomainHealthCheck check,
    IDomainHealthStore store,
    DomainAdmin admin,
    IAlertSink alerts,
    IAuditLog audit,
    TimeProvider time)
{
    public async Task<IReadOnlyList<DomainHealthReport>> RunAllAsync(CancellationToken ct = default)
    {
        var reports = new List<DomainHealthReport>();
        foreach (var domain in await admin.KnownDomainsAsync(ct))
        {
            reports.Add(await RunOneAsync(domain, ct));
        }

        return reports;
    }

    /// <summary>Check now (DOM-025), recorded in the audit log.</summary>
    public async Task<DomainHealthReport> CheckNowAsync(string domain, string caller, CancellationToken ct = default)
    {
        var report = await RunOneAsync(domain, ct);
        await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), "domain.checked", report.Domain, caller), ct);
        return report;
    }

    private async Task<DomainHealthReport> RunOneAsync(string domain, CancellationToken ct)
    {
        var report = await check.CheckAsync(domain, ct);
        var previous = await store.GetAsync(report.Domain, ct);
        foreach (var finding in report.Findings.Where(f => f.Severity >= FindingSeverity.Warning))
        {
            var known = previous?.Findings.Any(p => p.Code == finding.Code && p.Severity >= finding.Severity) == true;
            if (!known)
            {
                alerts.Raise(new Alert(
                    AlertKind.DomainProblem,
                    $"domain:{report.Domain}:{finding.Code}",
                    $"{(finding.Severity == FindingSeverity.Error ? "Problem" : "Warning")} for {report.Domain}",
                    finding.Text + "\nSee the Domains page in the mailgate admin."));
            }
        }

        await store.SaveAsync(report, ct);
        return report;
    }
}
