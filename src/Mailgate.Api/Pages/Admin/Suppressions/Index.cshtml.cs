using System.Globalization;
using Mailgate.Core.Admin;
using Mailgate.Core.Suppression;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Suppressions;

/// <summary>The suppression list (ADM-030, ADM-032): browse, search by part of an address, and add an address by hand.</summary>
public class SuppressionsIndexModel(ISuppressionStore store, SuppressionAdmin admin) : PageModel
{
    public const int PageSize = 50;
    private const int MaxPage = 100_000;

    public IReadOnlyList<SuppressionEntry> Entries { get; private set; } = [];

    public int Total { get; private set; }

    public int PageNumber { get; private set; } = 1;

    public bool HasMore => (PageNumber - 1) * PageSize + Entries.Count < Total;

    public string Search { get; private set; } = string.Empty;

    public string AddressTyped { get; private set; } = string.Empty;

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public string? Message { get; private set; }

    public Task OnGetAsync(string? q, string? p, CancellationToken ct) => LoadAsync(q, p, ct);

    public async Task<IActionResult> OnPostAddAsync(string? address, CancellationToken ct)
    {
        var outcome = await admin.AddAsync(address, Caller.Address(HttpContext), ct);
        await LoadAsync(null, null, ct);
        switch (outcome)
        {
            case SuppressionAddOutcome.Added:
                Message = $"{SuppressionAddress.Normalize(address)} was added. Mail to it will not be sent.";
                break;
            case SuppressionAddOutcome.AlreadyListed:
                Message = $"{SuppressionAddress.Normalize(address)} is already on the list. Its entry was not changed.";
                break;
            default:
                AddressTyped = address ?? string.Empty;
                Errors = new Dictionary<string, string> { ["Address"] = "Enter one email address, with no name, spaces or line breaks." };
                break;
        }

        return Page();
    }

    public string PageLink(int page) =>
        "/admin/suppressions?" + (Search.Length > 0 ? $"q={Uri.EscapeDataString(Search)}&" : string.Empty) + $"p={page}";

    private async Task LoadAsync(string? q, string? p, CancellationToken ct)
    {
        Search = (q ?? string.Empty).Trim();
        if (Search.Length > 320)
        {
            Search = Search[..320];
        }

        PageNumber = int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? Math.Clamp(number, 1, MaxPage) : 1;
        var page = await store.ListAsync(Search, (PageNumber - 1) * PageSize, PageSize, ct);
        Entries = page.Entries;
        Total = page.Total;
    }
}
