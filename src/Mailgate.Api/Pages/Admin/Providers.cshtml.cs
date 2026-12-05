using Mailgate.Core.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>Provider usage (ADM-023). Read only: it shows what rotation already keeps and changes nothing.</summary>
public class ProvidersModel(ProviderOverview overview) : PageModel
{
    public IReadOnlyList<ProviderStatus> Providers { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => Providers = await overview.GetAsync(ct);

    public IActionResult OnPost() => StatusCode(StatusCodes.Status405MethodNotAllowed);
}
