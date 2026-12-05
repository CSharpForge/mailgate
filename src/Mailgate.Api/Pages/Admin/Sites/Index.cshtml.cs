using Mailgate.Core.Sites;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Sites;

public class SitesIndexModel(ISiteStore store) : PageModel
{
    public IReadOnlyList<SiteRecord> Sites { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => Sites = await store.ListAsync(ct);
}
