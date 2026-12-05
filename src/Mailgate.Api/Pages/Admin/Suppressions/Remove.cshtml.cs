using Mailgate.Core.Admin;
using Mailgate.Core.Suppression;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Suppressions;

/// <summary>Removing an entry (ADM-031): a page that names the address and needs a ticked confirmation. An address not on the list is a 404.</summary>
public class RemoveSuppressionModel(ISuppressionStore store, SuppressionAdmin admin) : PageModel
{
    public SuppressionEntry Entry { get; private set; } = null!;

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public async Task<IActionResult> OnGetAsync(string? address, CancellationToken ct) => await LoadAsync(address, ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(string? address, string? confirm, CancellationToken ct)
    {
        if (!await LoadAsync(address, ct))
        {
            return NotFound();
        }

        if (confirm != "yes")
        {
            Errors = new Dictionary<string, string> { ["Confirm"] = "Tick the box to confirm that mail to this address may be sent again." };
            return Page();
        }

        return await admin.RemoveAsync(Entry.Address, Caller.Address(HttpContext), ct) ? Redirect("/admin/suppressions") : NotFound();
    }

    private async Task<bool> LoadAsync(string? address, CancellationToken ct)
    {
        var found = await store.FindAsync(address ?? string.Empty, ct);
        if (found is null)
        {
            return false;
        }

        Entry = found;
        return true;
    }
}
