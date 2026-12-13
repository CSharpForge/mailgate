using Mailgate.Core.Admin;
using Mailgate.Core.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Providers;

public enum WebhookState
{
    /// <summary>The provider has no webhooks mailgate can use.</summary>
    None,

    /// <summary>It has webhooks but no secret is stored, so its bounces are not tracked.</summary>
    Missing,

    Set,
}

/// <summary>
/// The Providers page (PRV-004, PRV-008, PRV-011; ADM-023): the From address, the rotation with each provider's use of its quota, and the
/// provider types that can still be added. Moving a provider and saving the From address are posted here.
/// </summary>
public class ProvidersModel(ProviderOverview overview, ProviderAdmin admin, ProviderRoster roster, IProviderStore store) : PageModel
{
    public IReadOnlyList<ProviderStatus> Providers { get; private set; } = [];

    public IReadOnlyDictionary<string, WebhookState> Webhooks { get; private set; } = new Dictionary<string, WebhookState>();

    public IReadOnlyDictionary<string, string> Problems { get; private set; } = new Dictionary<string, string>();

    public IReadOnlyList<IProviderAdapter> Available { get; private set; } = [];

    public string? Sender { get; private set; }

    /// <summary>Each stored provider's sending domains (PRV-011, PRV-017); empty for any domain.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Domains { get; private set; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>What was typed into a refused From address form, shown again so it can be corrected.</summary>
    public string? TypedSender { get; private set; }

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public string? Message { get; private set; }

    public async Task OnGetAsync(string? saved, CancellationToken ct)
    {
        Message = saved switch
        {
            "added" => "The provider is added. It sends from the next email.",
            "updated" => "Saved.",
            "removed" => "The provider is removed.",
            _ => null,
        };
        await LoadAsync(ct);
    }

    public async Task<IActionResult> OnPostSenderAsync(string? address, CancellationToken ct)
    {
        var result = await admin.SetSenderAsync(address, Caller.Address(HttpContext), ct);
        Errors = result.Errors;
        Message = result.Succeeded ? "The From address is saved." : null;
        TypedSender = result.Succeeded ? null : address;
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostMoveAsync(string? name, string? direction, CancellationToken ct)
    {
        if (direction is not ("up" or "down"))
        {
            return BadRequest();
        }

        var result = await admin.MoveAsync(name, up: direction == "up", Caller.Address(HttpContext), ct);
        if (result.NotFound)
        {
            return NotFound();
        }

        await LoadAsync(ct);
        return Page();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var snapshot = roster.Current;
        Providers = await overview.GetAsync(ct);
        Problems = snapshot.Problems;
        Sender = await store.GetSenderAddressAsync(ct);
        Domains = (await store.ListAsync(ct)).ToDictionary(p => p.Name, p => p.Domains ?? [], StringComparer.OrdinalIgnoreCase);
        Available = await admin.AvailableAsync(ct);
        Webhooks = Providers.ToDictionary(
            p => p.Name,
            p => admin.FindAdapter(p.Name) is not { HasWebhooks: true } ? WebhookState.None
                : snapshot.Receivers.ContainsKey(p.Name) ? WebhookState.Set
                : WebhookState.Missing,
            StringComparer.OrdinalIgnoreCase);
    }
}
