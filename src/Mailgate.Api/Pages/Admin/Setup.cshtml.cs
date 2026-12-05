using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>The first-run page. Once an owner exists it answers like a path that does not exist (404).</summary>
public class SetupModel(OwnerService owner) : PageModel
{
    public string? Error { get; private set; }

    public string? Key { get; private set; }

    public string? Step { get; private set; }

    public IReadOnlyList<string> RecoveryCodes { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await owner.HasOwnerAsync(ct) ? NotFound() : Page();

    public async Task<IActionResult> OnPostBeginAsync(
        string? setupCode, string? userName, string? password, string? confirmPassword, CancellationToken ct) =>
        Show(await owner.BeginSetupAsync(setupCode, userName, password, confirmPassword, Caller.Address(HttpContext), ct));

    public async Task<IActionResult> OnPostCompleteAsync(string? step, string? code, CancellationToken ct) =>
        Show(await owner.CompleteSetupAsync(step, code, Caller.Address(HttpContext), ct));

    private IActionResult Show(SetupResult result)
    {
        if (result.Outcome == SetupOutcome.Closed)
        {
            return NotFound();
        }

        Error = result.Message;
        Key = result.Key;
        Step = result.Step;
        RecoveryCodes = result.RecoveryCodes ?? [];
        return Page();
    }
}
