using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>/admin sends the visitor where they need to go: home, sign-in, or (before there is an owner) setup.</summary>
public class IndexModel(OwnerService owner) : PageModel
{
    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return Redirect("/admin/home");
        }

        return Redirect(await owner.HasOwnerAsync(ct) ? AdminSetup.SignInPath : "/admin/setup");
    }
}
