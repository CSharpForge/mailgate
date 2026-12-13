using Mailgate.Core.Providers;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>The overview. It warns while nothing can be sent (PRV-011) and links to every section, Alerts included (ALR-014).</summary>
public class HomeModel(ProviderRoster roster) : PageModel
{
    public int ProviderCount { get; private set; }

    public void OnGet()
    {
        ProviderCount = roster.Current.Rotation.Count;
    }
}
