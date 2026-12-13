using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

public class SignInModel(OwnerService owner) : PageModel
{
    public bool Failed { get; private set; }

    public IActionResult OnGet() => User.Identity?.IsAuthenticated == true ? Redirect("/admin/home") : Page();

    public async Task<IActionResult> OnPostAsync(string? userName, string? password, string? keepSignedIn, CancellationToken ct)
    {
        if (await owner.SignInAsync(userName, password, Caller.Address(HttpContext), keepSignedIn == "yes", ct))
        {
            return Redirect("/admin/home");
        }

        // The same answer whatever was wrong: the name, the password, a lock or a block.
        Failed = true;
        return Page();
    }
}
