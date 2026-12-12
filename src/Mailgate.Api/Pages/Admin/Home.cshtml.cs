using Mailgate.Core.Providers;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>The overview. It warns while nothing can be sent (PRV-011).</summary>
public class HomeModel(ProviderRoster roster) : PageModel
{
    public string? Sender { get; private set; }

    public int ProviderCount { get; private set; }

    public void OnGet()
    {
        Sender = roster.Current.SenderAddress;
        ProviderCount = roster.Current.Rotation.Count;
    }
}
