using Mailgate.Core.Alerts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Alerts;

/// <summary>The Alerts page (alerts.md ALR-010, ALR-011, ALR-014): the channels, a test per channel, and the form to add one.</summary>
public class AlertsModel(AlertAdmin admin) : PageModel
{
    public IReadOnlyList<AlertChannel> Channels { get; private set; } = [];

    public IReadOnlyList<IAlertChannelType> Types => admin.Types;

    public IReadOnlyDictionary<int, string> Problems { get; private set; } = new Dictionary<int, string>();

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public string? Message { get; private set; }

    /// <summary>What was typed into a refused add form, except the target (ALR-011).</summary>
    public string? TypedName { get; private set; }

    public string? TypedType { get; private set; }

    public async Task OnGetAsync(string? saved, CancellationToken ct)
    {
        Message = saved switch
        {
            "updated" => "Saved.",
            "removed" => "The channel is removed.",
            _ => null,
        };
        await LoadAsync(ct);
    }

    public async Task<IActionResult> OnPostAddAsync(string? type, string? name, string? target, CancellationToken ct)
    {
        var change = await admin.AddAsync(new AlertChannelForm(type, name, target, Enabled: true), Caller.Address(HttpContext), ct);
        Show(change);
        if (!change.Succeeded)
        {
            TypedName = name;
            TypedType = type;
        }

        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostTestAsync(int id, CancellationToken ct)
    {
        var change = await admin.TestAsync(id, Caller.Address(HttpContext), ct);
        if (change.NotFound)
        {
            return NotFound();
        }

        Show(change);
        await LoadAsync(ct);
        return Page();
    }

    private void Show(AlertChange change)
    {
        Errors = change.Errors;
        Message = change.Succeeded ? change.Note : null;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Channels = await admin.ListAsync(ct);
        Problems = admin.Problems;
    }
}
