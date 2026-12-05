using Mailgate.Core.Admin;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>The audit log, read only: this page has no handler that changes anything.</summary>
public class AuditModel(IAuditLog audit) : PageModel
{
    private const int PageSize = 50;

    public IReadOnlyList<AuditEntry> Entries { get; private set; } = [];

    public int PageNumber { get; private set; } = 1;

    public bool HasMore { get; private set; }

    public async Task OnGetAsync(int? p, CancellationToken ct)
    {
        PageNumber = Math.Max(1, p ?? 1);
        var skip = (PageNumber - 1) * PageSize;
        Entries = await audit.ListAsync(skip, PageSize, ct);
        HasMore = skip + Entries.Count < await audit.CountAsync(ct);
    }
}
