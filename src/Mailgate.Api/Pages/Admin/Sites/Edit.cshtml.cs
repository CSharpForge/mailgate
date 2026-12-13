using Mailgate.Core.Sites;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Sites;

/// <summary>Edit one site, make it a new key, or disable and enable it. An unknown id is a 404 for every action.</summary>
public class EditSiteModel(SiteAdmin admin, ISiteStore store) : PageModel
{
    public SiteRecord Site { get; private set; } = null!;

    public SiteForm Form { get; private set; } = new(null, null, null, null, null);

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public string? Message { get; private set; }

    /// <summary>A key made by this request, shown in this one response and nowhere else.</summary>
    public string? Key { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? id, CancellationToken ct) => await LoadAsync(id, null, ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(
        string? id, string? displayName, string? replyTo, string? ratePerMinute, string? allowedNetworks, string? fromAddress, CancellationToken ct)
    {
        var submitted = new SiteForm(null, displayName, replyTo, ratePerMinute, allowedNetworks, fromAddress);
        var result = await admin.UpdateAsync(id ?? string.Empty, submitted, Caller.Address(HttpContext), ct);
        if (result.NotFound)
        {
            return NotFound();
        }

        // After a refusal the form keeps what was typed, so it can be corrected.
        await LoadAsync(id, result.Succeeded ? null : submitted, ct);
        Errors = result.Errors;
        Message = result.Succeeded ? "Saved." : null;
        return Page();
    }

    public async Task<IActionResult> OnPostRotateAsync(string? id, string? confirm, CancellationToken ct)
    {
        if (!await LoadAsync(id, null, ct))
        {
            return NotFound();
        }

        if (confirm != "yes")
        {
            Errors = new Dictionary<string, string> { ["Confirm"] = "Tick the box to confirm that the current key should stop working." };
            return Page();
        }

        var result = await admin.RotateKeyAsync(Site.Id, Caller.Address(HttpContext), ct);
        await LoadAsync(id, null, ct);
        Key = result.Key;
        Message = "A new key was made.";
        return Page();
    }

    public Task<IActionResult> OnPostDisableAsync(string? id, CancellationToken ct) => SetEnabledAsync(id, false, "The site is disabled.", ct);

    public Task<IActionResult> OnPostEnableAsync(string? id, CancellationToken ct) => SetEnabledAsync(id, true, "The site is enabled.", ct);

    private async Task<IActionResult> SetEnabledAsync(string? id, bool enabled, string message, CancellationToken ct)
    {
        var result = await admin.SetEnabledAsync(id ?? string.Empty, enabled, Caller.Address(HttpContext), ct);
        if (result.NotFound)
        {
            return NotFound();
        }

        await LoadAsync(id, null, ct);
        Message = message;
        return Page();
    }

    /// <summary>Loads the site (false when there is none) and fills the form from it, or from what was just submitted.</summary>
    private async Task<bool> LoadAsync(string? id, SiteForm? submitted, CancellationToken ct)
    {
        var site = (await store.ListAsync(ct)).FirstOrDefault(s => string.Equals(s.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (site is null)
        {
            return false;
        }

        Site = site;
        Form = submitted ?? new SiteForm(site.Id, site.DisplayName, site.ReplyTo, site.RatePerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture), string.Join('\n', site.AllowedNetworks), site.FromAddress);
        return true;
    }
}
