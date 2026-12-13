using Mailgate.Core.Sites;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Sites;

public class NewSiteModel(SiteAdmin admin) : PageModel
{
    public SiteForm Form { get; private set; } = new(null, null, null, "60", null, null);

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    /// <summary>The new key, shown in this one response and nowhere else.</summary>
    public string? Key { get; private set; }

    public string? CreatedId { get; private set; }

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync(
        string? id, string? displayName, string? replyTo, string? ratePerMinute, string? allowedNetworks, string? fromAddress, CancellationToken ct)
    {
        Form = new SiteForm(id, displayName, replyTo, ratePerMinute, allowedNetworks, fromAddress);
        var result = await admin.CreateAsync(Form, Caller.Address(HttpContext), ct);
        Errors = result.Errors;
        Key = result.Key;
        CreatedId = Form.Id?.Trim();
        return Page();
    }
}
