using Mailgate.Core.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Providers;

/// <summary>Adds one provider of a type that is not set up yet (PRV-005, PRV-006). An unknown or taken type goes back to the list.</summary>
public class NewProviderModel(ProviderAdmin admin) : PageModel
{
    public ProviderFormView Form { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(string? type, CancellationToken ct)
    {
        var adapter = (await admin.AvailableAsync(ct)).FirstOrDefault(a => string.Equals(a.Name, type, StringComparison.OrdinalIgnoreCase));
        if (adapter is null)
        {
            return Redirect("/admin/providers");
        }

        Form = ProviderFormView.Blank(adapter);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? type, CancellationToken ct)
    {
        var adapter = admin.FindAdapter(type);
        if (adapter is null)
        {
            return NotFound();
        }

        var typed = ProviderFormView.Read(adapter, Request.Form);
        var result = await admin.AddAsync(adapter.Name, typed, Caller.Address(HttpContext), ct);
        if (result.Succeeded)
        {
            return Redirect("/admin/providers?saved=added" + KeyCheckQuery.For(result.KeyCheck));
        }

        Form = ProviderFormView.Blank(adapter).Again(typed, result.Errors);
        return Page();
    }
}
