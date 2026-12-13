using Mailgate.Core.Admin;
using Mailgate.Core.Alerts;
using Mailgate.Core.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>The overview. It warns while nothing can be sent (PRV-011) and shows whether Discord alerts are on, with a test (ALR-010).</summary>
public class HomeModel(ProviderRoster roster, IAlertSink alerts, IAuditLog audit, TimeProvider time) : PageModel
{
    public int ProviderCount { get; private set; }

    public bool AlertsOn => alerts.Enabled;

    public string? Message { get; private set; }

    public void OnGet()
    {
        ProviderCount = roster.Current.Rotation.Count;
    }

    public async Task<IActionResult> OnPostTestAlertAsync(CancellationToken ct)
    {
        ProviderCount = roster.Current.Rotation.Count;
        if (!alerts.Enabled)
        {
            return BadRequest();
        }

        alerts.Raise(new Alert(
            AlertKind.Test,
            "test",
            "Test alert from mailgate",
            "This is a test. Failures will be posted to this channel."));
        await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), "alerts.tested", "discord", Caller.Address(HttpContext)), ct);
        Message = "A test alert is on its way to Discord.";
        return Page();
    }
}
