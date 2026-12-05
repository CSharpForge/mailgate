using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>Signing out only ever happens by a form post (so a link on another site cannot do it).</summary>
public class SignOutModel(OwnerService owner) : PageModel
{
    public IActionResult OnGet() => Redirect("/admin/home");

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await owner.SignOutAsync(User, Caller.Address(HttpContext), ct);
        return Redirect(AdminSetup.SignInPath);
    }
}
