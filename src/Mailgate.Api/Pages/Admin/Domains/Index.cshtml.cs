using Mailgate.Core.Domains;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Domains;

/// <summary>
/// The Domains page (domains.md DOM-001, DOM-013, DOM-025): the domains to set up with their last health check, a form to open any domain,
/// and the Cloudflare token.
/// </summary>
public class DomainsModel(DomainAdmin admin, IDomainHealthStore reports) : PageModel
{
    public IReadOnlyList<string> Domains { get; private set; } = [];

    public IReadOnlyDictionary<string, DomainHealthReport> Health { get; private set; } = new Dictionary<string, DomainHealthReport>();

    public bool HasToken { get; private set; }

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public string? Message { get; private set; }

    public async Task OnGetAsync(string? invalid, CancellationToken ct)
    {
        if (invalid is not null)
        {
            Errors = new Dictionary<string, string> { ["Domain"] = "Enter one domain name, such as example.com." };
        }

        await LoadAsync(ct);
    }

    public async Task<IActionResult> OnPostTokenAsync(string? token, CancellationToken ct)
    {
        var change = await admin.SetTokenAsync(token, Caller.Address(HttpContext), ct);
        Show(change, "Token");
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveTokenAsync(CancellationToken ct)
    {
        Show(await admin.RemoveTokenAsync(Caller.Address(HttpContext), ct), "Token");
        await LoadAsync(ct);
        return Page();
    }

    private void Show(DomainChange change, string field)
    {
        Message = change.Succeeded ? string.Join(' ', change.Notes) : null;
        Errors = change.Error is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [field] = change.Error };
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Domains = await admin.KnownDomainsAsync(ct);
        Health = (await reports.ListAsync(ct)).ToDictionary(r => r.Domain, StringComparer.OrdinalIgnoreCase);
        HasToken = await admin.HasTokenAsync(ct);
    }
}
