using Mailgate.Core.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Providers;

/// <summary>Edits or removes one provider (PRV-007, PRV-009, PRV-014). An unknown name is a 404 for every action.</summary>
public class EditProviderModel(ProviderAdmin admin, ProviderRoster roster) : PageModel
{
    public ProviderFormView Form { get; private set; } = null!;

    /// <summary>Why the provider is not in rotation, if it is not.</summary>
    public string? Problem { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? name, CancellationToken ct) =>
        await LoadAsync(name, ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(string? name, CancellationToken ct)
    {
        if (!await LoadAsync(name, ct))
        {
            return NotFound();
        }

        var typed = ProviderFormView.Read(Form.Adapter, Request.Form);
        var result = await admin.UpdateAsync(name, typed, Caller.Address(HttpContext), ct);
        if (result.NotFound)
        {
            return NotFound();
        }

        if (result.Succeeded)
        {
            return Redirect("/admin/providers?saved=updated" + KeyCheckQuery.For(result.KeyCheck));
        }

        Form = Form.Again(typed, result.Errors);
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(string? name, string? confirm, CancellationToken ct)
    {
        if (!await LoadAsync(name, ct))
        {
            return NotFound();
        }

        var result = await admin.RemoveAsync(name, confirm == "yes", Caller.Address(HttpContext), ct);
        if (result.Succeeded)
        {
            return Redirect("/admin/providers?saved=removed");
        }

        Form = Form with { Errors = result.Errors };
        return Page();
    }

    private async Task<bool> LoadAsync(string? name, CancellationToken ct)
    {
        var stored = await admin.FindAsync(name, ct);
        var adapter = admin.FindAdapter(stored?.Name);
        if (stored is null || adapter is null)
        {
            return false;
        }

        Form = ProviderFormView.From(adapter, stored);
        Problem = roster.Current.Problems.GetValueOrDefault(stored.Name);
        return true;
    }
}
