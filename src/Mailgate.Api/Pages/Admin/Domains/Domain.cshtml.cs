using Mailgate.Core.Domains;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Domains;

/// <summary>
/// One domain (domains.md DOM-002 to DOM-004, DOM-010, DOM-014, DOM-025): each provider's state, the DNS plan, the last health check,
/// and the four actions. A name that is
/// not one domain sends the owner back to the Domains page.
/// </summary>
public class DomainModel(DomainAdmin admin, DomainHealthMonitor health, IDomainHealthStore reports) : PageModel
{
    public DomainHealthReport? Health { get; private set; }

    public DomainView View { get; private set; } = null!;

    public IReadOnlyList<string> Notes { get; private set; } = [];

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public async Task<IActionResult> OnGetAsync(string? name, CancellationToken ct) =>
        await Run(name, async domain => (await admin.ViewAsync(domain, ct), DomainChange.Ok()));

    /// <summary>DOM-003: adds the domain at the ticked providers only (<c>Providers</c>, one value per tick box).</summary>
    public Task<IActionResult> OnPostAddAsync(string? name, string[]? providers, CancellationToken ct) =>
        Run(name, domain => admin.AddAsync(domain, providers ?? [], Caller.Address(HttpContext), ct));

    public Task<IActionResult> OnPostApplyAsync(string? name, string? confirm, CancellationToken ct) =>
        Run(name, domain => admin.ApplyAsync(domain, confirm == "yes", Caller.Address(HttpContext), ct));

    public Task<IActionResult> OnPostVerifyAsync(string? name, CancellationToken ct) =>
        Run(name, domain => admin.VerifyAsync(domain, Caller.Address(HttpContext), ct));

    public Task<IActionResult> OnPostCheckAsync(string? name, CancellationToken ct) =>
        Run(name, async domain =>
        {
            var report = await health.CheckNowAsync(domain, Caller.Address(HttpContext), ct);
            return (await admin.ViewAsync(domain, ct), DomainChange.Ok($"Checked {report.Domain}: {Summary(report)}."));
        });

    public static string Summary(DomainHealthReport report) => report.Worst switch
    {
        null => "no problems found",
        FindingSeverity.Info => "no problems, " + Count(report, FindingSeverity.Info, "note"),
        _ => string.Join(", ", new[]
        {
            Count(report, FindingSeverity.Error, "error"),
            Count(report, FindingSeverity.Warning, "warning"),
            Count(report, FindingSeverity.Info, "note"),
        }.Where(s => s.Length > 0)),
    };

    private static string Count(DomainHealthReport report, FindingSeverity severity, string noun)
    {
        var n = report.Findings.Count(f => f.Severity == severity);
        return n == 0 ? "" : $"{n} {noun}{(n == 1 ? "" : "s")}";
    }

    private async Task<IActionResult> Run(string? name, Func<string, Task<(DomainView View, DomainChange Change)>> action)
    {
        var domain = DomainAdmin.ParseDomain(name);
        if (domain is null)
        {
            return Redirect("/admin/domains?invalid=1");
        }

        var (view, change) = await action(domain);
        View = view;
        Health = await reports.GetAsync(domain, HttpContext.RequestAborted);
        Notes = change.Notes;
        Errors = change.Error is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Dns"] = change.Error };
        return Page();
    }
}
