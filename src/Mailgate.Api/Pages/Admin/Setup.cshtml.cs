using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>The first-run page, one step. Once an owner exists it answers like a path that does not exist (404), whatever is asked of it.</summary>
public class SetupModel(OwnerService owner) : PageModel
{
    public string? Error { get; private set; }

    public bool Done { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await owner.HasOwnerAsync(ct) ? NotFound() : Page();

    public async Task<IActionResult> OnPostAsync(
        string? setupCode, string? userName, string? password, string? confirmPassword, CancellationToken ct)
    {
        var result = await owner.SetupAsync(setupCode, userName, password, confirmPassword, Caller.Address(HttpContext), ct);
        if (result.Outcome == SetupOutcome.Closed)
        {
            return NotFound();
        }

        Error = result.Message;
        Done = result.Outcome == SetupOutcome.Done;
        return Page();
    }

    /// <summary>
    /// A request naming a handler this page does not have (such as the old two-step setup's) would otherwise render the page without
    /// running any check. It is answered as the page itself: 404 once an owner exists.
    /// </summary>
    public override Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context)
    {
        if (context.HandlerMethod is null || Request.Query.ContainsKey("handler"))
        {
            context.HandlerMethod = context.ActionDescriptor.HandlerMethods.First(h => h.HttpMethod == "Get");
        }

        return Task.CompletedTask;
    }
}
