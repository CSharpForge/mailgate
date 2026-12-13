using Mailgate.Core.Alerts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Alerts;

/// <summary>Edits or removes one alert channel (alerts.md ALR-012, ALR-013). An unknown id is a 404.</summary>
public class EditAlertChannelModel(AlertAdmin admin) : PageModel
{
    public AlertChannel Channel { get; private set; } = null!;

    public IAlertChannelType? Type { get; private set; }

    public string? Problem { get; private set; }

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public string? TypedName { get; private set; }

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct) => await LoadAsync(id, ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(int id, string? name, string? target, string? enabled, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct))
        {
            return NotFound();
        }

        var change = await admin.UpdateAsync(id, new AlertChannelForm(Channel.Type, name, target, enabled == "yes"), Caller.Address(HttpContext), ct);
        if (change.NotFound)
        {
            return NotFound();
        }

        if (change.Succeeded)
        {
            return Redirect("/admin/alerts?saved=updated");
        }

        Errors = change.Errors;
        TypedName = name;
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(int id, string? confirm, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct))
        {
            return NotFound();
        }

        var change = await admin.RemoveAsync(id, confirm == "yes", Caller.Address(HttpContext), ct);
        if (change.Succeeded)
        {
            return Redirect("/admin/alerts?saved=removed");
        }

        Errors = change.Errors;
        return Page();
    }

    private async Task<bool> LoadAsync(int id, CancellationToken ct)
    {
        var channel = await admin.FindAsync(id, ct);
        if (channel is null)
        {
            return false;
        }

        Channel = channel;
        Type = admin.Types.FirstOrDefault(t => string.Equals(t.Type, channel.Type, StringComparison.OrdinalIgnoreCase));
        Problem = admin.Problems.GetValueOrDefault(id);
        return true;
    }
}
