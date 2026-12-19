using Mailgate.Core.Templates;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Templates;

/// <summary>Every template with its site, name and last change (templates.md TPL-008).</summary>
public class TemplatesIndexModel(TemplateAdmin admin) : PageModel
{
    public IReadOnlyList<MessageTemplate> Templates { get; private set; } = [];

    public string? Removed { get; private set; }

    public async Task OnGetAsync(string? removed, CancellationToken ct)
    {
        Removed = removed;
        Templates = await admin.ListAsync(ct);
    }
}
