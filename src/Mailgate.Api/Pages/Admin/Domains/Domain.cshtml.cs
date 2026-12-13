using Mailgate.Core.Domains;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Domains;

/// <summary>
/// One domain (domains.md DOM-002 to DOM-004, DOM-010, DOM-014): each provider's state, the DNS plan, and the three actions. A name that is
/// not one domain sends the owner back to the Domains page.
/// </summary>
public class DomainModel(DomainAdmin admin) : PageModel
{
    public DomainView View { get; private set; } = null!;

    public IReadOnlyList<string> Notes { get; private set; } = [];

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public async Task<IActionResult> OnGetAsync(string? name, CancellationToken ct) =>
        await Run(name, async domain => (await admin.ViewAsync(domain, ct), DomainChange.Ok()));

    public Task<IActionResult> OnPostAddAsync(string? name, CancellationToken ct) =>
        Run(name, domain => admin.AddAsync(domain, Caller.Address(HttpContext), ct));

    public Task<IActionResult> OnPostApplyAsync(string? name, string? confirm, CancellationToken ct) =>
        Run(name, domain => admin.ApplyAsync(domain, confirm == "yes", Caller.Address(HttpContext), ct));

    public Task<IActionResult> OnPostVerifyAsync(string? name, CancellationToken ct) =>
        Run(name, domain => admin.VerifyAsync(domain, Caller.Address(HttpContext), ct));

    private async Task<IActionResult> Run(string? name, Func<string, Task<(DomainView View, DomainChange Change)>> action)
    {
        var domain = DomainAdmin.ParseDomain(name);
        if (domain is null)
        {
            return Redirect("/admin/domains?invalid=1");
        }

        var (view, change) = await action(domain);
        View = view;
        Notes = change.Notes;
        Errors = change.Error is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Dns"] = change.Error };
        return Page();
    }
}
