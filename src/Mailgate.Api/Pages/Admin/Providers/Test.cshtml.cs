using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Providers;

/// <summary>Sends one test message straight through one provider (PRV-022 to PRV-027). A name not in rotation is a 404.</summary>
public class TestProviderModel(ProviderTester tester) : PageModel
{
    public ProviderTestPage Test { get; private set; } = null!;

    public ProviderTestForm Form { get; private set; } = new(null, null);

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    /// <summary>What the provider answered, after a test was sent.</summary>
    public ProviderTestResult? Result { get; private set; }

    public bool Accepted => Result?.Send?.Outcome == SendOutcome.Sent;

    public async Task<IActionResult> OnGetAsync(string? name, CancellationToken ct)
    {
        var page = await tester.PageAsync(name, ct);
        if (page is null)
        {
            return NotFound();
        }

        Test = page;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? name, string? siteId, string? recipient, CancellationToken ct)
    {
        var page = await tester.PageAsync(name, ct);
        if (page is null)
        {
            return NotFound();
        }

        Test = page;
        Form = new ProviderTestForm(siteId, recipient);
        var result = await tester.SendAsync(name, Form, Caller.Address(HttpContext), ct);
        if (result.NotFound)
        {
            return NotFound();
        }

        if (result.Succeeded)
        {
            Result = result;
        }
        else
        {
            Errors = result.Errors;
        }

        return Page();
    }
}
