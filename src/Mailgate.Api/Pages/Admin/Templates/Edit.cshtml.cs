using Mailgate.Core.Sites;
using Mailgate.Core.Templates;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin.Templates;

/// <summary>
/// Creates a template (no id) or shows one to change, preview or remove (templates.md TPL-008, TPL-009). Saving redirects to the template's
/// page; an unknown id answers 404.
/// </summary>
public class EditTemplateModel(TemplateAdmin admin, ISiteStore sites) : PageModel
{
    public Guid? Id { get; private set; }

    public MessageTemplate? Template { get; private set; }

    public TemplateForm Form { get; private set; } = new(null, null, null, null, null);

    public IReadOnlyList<SiteRecord> Sites { get; private set; } = [];

    public IReadOnlyList<string> Placeholders { get; private set; } = [];

    public IReadOnlyDictionary<string, string> Samples { get; private set; } = new Dictionary<string, string>();

    public TemplatePreview? Preview { get; private set; }

    public bool Saved { get; private set; }

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public async Task<IActionResult> OnGetAsync(Guid? id, string? saved, CancellationToken ct)
    {
        Saved = saved is not null;
        return await LoadAsync(id, ct) ? Page() : NotFound();
    }

    public async Task<IActionResult> OnPostAsync(
        Guid? id, string? siteId, string? name, string? subject, string? htmlBody, string? textBody, CancellationToken ct)
    {
        var form = new TemplateForm(siteId, name?.Trim(), subject, htmlBody, textBody);
        var change = id is { } existing
            ? await admin.UpdateAsync(existing, form, Caller.Address(HttpContext), ct)
            : await admin.CreateAsync(form, Caller.Address(HttpContext), ct);
        if (change.NotFound)
        {
            return NotFound();
        }

        if (change.Succeeded)
        {
            return Redirect($"/admin/templates/edit?id={change.Template!.Id}&saved=1");
        }

        await LoadAsync(id, ct);
        Form = form;
        Errors = change.Errors;
        return Page();
    }

    public async Task<IActionResult> OnPostPreviewAsync(Guid? id, [FromForm] Dictionary<string, string>? sample, CancellationToken ct)
    {
        if (id is null || !await LoadAsync(id, ct))
        {
            return NotFound();
        }

        Samples = (sample ?? []).Where(kv => Placeholders.Contains(kv.Key, StringComparer.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value ?? string.Empty, StringComparer.Ordinal);
        Preview = TemplateAdmin.Preview(Template!, Samples);
        Errors = Preview.Errors;
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(Guid? id, string? confirm, CancellationToken ct)
    {
        if (id is null)
        {
            return NotFound();
        }

        var change = await admin.RemoveAsync(id.Value, confirm == "yes", Caller.Address(HttpContext), ct);
        if (change.NotFound)
        {
            return NotFound();
        }

        if (change.Succeeded)
        {
            return Redirect("/admin/templates?removed=" + Uri.EscapeDataString($"{change.Template!.SiteId}/{change.Template.Name}"));
        }

        await LoadAsync(id, ct);
        Errors = change.Errors;
        return Page();
    }

    private async Task<bool> LoadAsync(Guid? id, CancellationToken ct)
    {
        Id = id;
        Sites = await sites.ListAsync(ct);
        if (id is null)
        {
            return true;
        }

        Template = await admin.GetAsync(id.Value, ct);
        if (Template is null)
        {
            return false;
        }

        Form = new TemplateForm(Template.SiteId, Template.Name, Template.Subject, Template.HtmlBody, Template.TextBody);
        Placeholders = TemplateAdmin.Placeholders(Template);
        return true;
    }
}
