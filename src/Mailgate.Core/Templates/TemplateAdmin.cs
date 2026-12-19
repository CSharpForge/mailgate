using System.Text;
using System.Text.RegularExpressions;
using Mailgate.Core.Admin;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;

namespace Mailgate.Core.Templates;

/// <summary>What the owner entered on a template's page. <see cref="SiteId"/> counts only when the template is created.</summary>
public sealed record TemplateForm(string? SiteId, string? Name, string? Subject, string? HtmlBody, string? TextBody);

/// <summary>The outcome of a change: errors keyed by form field, the template as stored, or NotFound.</summary>
public sealed record TemplateChange(IReadOnlyDictionary<string, string> Errors, MessageTemplate? Template = null, bool NotFound = false)
{
    public bool Succeeded => Errors.Count == 0 && !NotFound;

    public static TemplateChange Missing { get; } = new(new Dictionary<string, string>(), NotFound: true);

    public static TemplateChange Refused(string field, string error) => new(new Dictionary<string, string> { [field] = error });
}

/// <summary>A template rendered with sample values, or the errors that stopped it.</summary>
public sealed record TemplatePreview(IReadOnlyDictionary<string, string> Errors, string? Subject, string? HtmlBody, string? TextBody);

/// <summary>The rules behind the admin Templates pages (templates.md TPL-001, TPL-002, TPL-008, TPL-009).</summary>
public sealed partial class TemplateAdmin(ITemplateStore store, ISiteStore sites, IAuditLog audit, TimeProvider time)
{
    public const int MaxNameLength = 64;

    [GeneratedRegex("^[a-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    public static bool IsName(string? name) => name is not null && NamePattern().IsMatch(name);

    public Task<IReadOnlyList<MessageTemplate>> ListAsync(CancellationToken ct = default) => store.ListAsync(ct);

    public Task<MessageTemplate?> GetAsync(Guid id, CancellationToken ct = default) => store.GetAsync(id, ct);

    public async Task<TemplateChange> CreateAsync(TemplateForm form, string caller, CancellationToken ct = default)
    {
        var errors = Check(form);
        var siteId = form.SiteId?.Trim();
        var site = string.IsNullOrEmpty(siteId) ? null : (await sites.ListAsync(ct)).FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
        if (site is null)
        {
            errors["SiteId"] = "Choose one of your sites.";
        }

        if (errors.Count > 0)
        {
            return new TemplateChange(errors);
        }

        var template = new MessageTemplate(Guid.NewGuid(), site!.Id, form.Name!, form.Subject!, Blank(form.HtmlBody), Blank(form.TextBody), time.GetUtcNow());
        if (!await store.AddAsync(template, ct))
        {
            return TemplateChange.Refused("Name", NameTaken(site.Id));
        }

        await AuditAsync("template.created", template, caller, ct);
        return new TemplateChange(new Dictionary<string, string>(), template);
    }

    public async Task<TemplateChange> UpdateAsync(Guid id, TemplateForm form, string caller, CancellationToken ct = default)
    {
        var current = await store.GetAsync(id, ct);
        if (current is null)
        {
            return TemplateChange.Missing;
        }

        var errors = Check(form);
        if (errors.Count > 0)
        {
            return new TemplateChange(errors);
        }

        var template = current with
        {
            Name = form.Name!,
            Subject = form.Subject!,
            HtmlBody = Blank(form.HtmlBody),
            TextBody = Blank(form.TextBody),
            UpdatedAt = time.GetUtcNow(),
        };
        if (!await store.UpdateAsync(template, ct))
        {
            return await store.GetAsync(id, ct) is null ? TemplateChange.Missing : TemplateChange.Refused("Name", NameTaken(current.SiteId));
        }

        await AuditAsync("template.updated", template, caller, ct);
        return new TemplateChange(new Dictionary<string, string>(), template);
    }

    public async Task<TemplateChange> RemoveAsync(Guid id, bool confirmed, string caller, CancellationToken ct = default)
    {
        var current = await store.GetAsync(id, ct);
        if (current is null)
        {
            return TemplateChange.Missing;
        }

        if (!confirmed)
        {
            return TemplateChange.Refused("Confirm", "Tick the box to confirm. Sites that still send with this template will be refused.");
        }

        if (!await store.RemoveAsync(id, ct))
        {
            return TemplateChange.Missing;
        }

        await AuditAsync("template.removed", current, caller, ct);
        return new TemplateChange(new Dictionary<string, string>(), current);
    }

    /// <summary>The placeholders a template uses, in order of first use (subject, HTML body, text body).</summary>
    public static IReadOnlyList<string> Placeholders(MessageTemplate template) =>
        TemplateRenderer.Names(template.Subject, template.HtmlBody, template.TextBody);

    /// <summary>The template rendered with sample values (TPL-009). Nothing is stored, sent or audited.</summary>
    public static TemplatePreview Preview(MessageTemplate template, IReadOnlyDictionary<string, string> values)
    {
        var missing = TemplateRenderer.Missing(Placeholders(template), values);
        if (missing.Count > 0)
        {
            return new TemplatePreview(new Dictionary<string, string> { ["Values"] = $"No value for: {string.Join(", ", missing)}." }, null, null, null);
        }

        return new TemplatePreview(
            new Dictionary<string, string>(),
            TemplateRenderer.Render(template.Subject, values, html: false),
            template.HtmlBody is null ? null : TemplateRenderer.Render(template.HtmlBody, values, html: true),
            template.TextBody is null ? null : TemplateRenderer.Render(template.TextBody, values, html: false));
    }

    private static Dictionary<string, string> Check(TemplateForm form)
    {
        var errors = new Dictionary<string, string>();
        if (!IsName(form.Name))
        {
            errors["Name"] = $"Use 1 to {MaxNameLength} lower-case letters, digits and dashes, such as password-reset.";
        }

        if (string.IsNullOrWhiteSpace(form.Subject) || form.Subject.Length > EmailRequestValidator.MaxSubjectLength || form.Subject.Any(char.IsControl))
        {
            errors["Subject"] = $"Required, at most {EmailRequestValidator.MaxSubjectLength} characters, no line breaks.";
        }
        else if (!TemplateRenderer.IsBalanced(form.Subject))
        {
            errors["Subject"] = Unbalanced;
        }

        if (string.IsNullOrWhiteSpace(form.HtmlBody) && string.IsNullOrWhiteSpace(form.TextBody))
        {
            errors["Body"] = "Write an HTML body, a text body or both.";
        }
        else if (Encoding.UTF8.GetByteCount(form.HtmlBody ?? "") + Encoding.UTF8.GetByteCount(form.TextBody ?? "") > EmailRequestValidator.MaxBodyBytes)
        {
            errors["Body"] = $"The bodies together must be at most {EmailRequestValidator.MaxBodyBytes / 1024} KB.";
        }

        if (!TemplateRenderer.IsBalanced(form.HtmlBody))
        {
            errors["HtmlBody"] = Unbalanced;
        }

        if (!TemplateRenderer.IsBalanced(form.TextBody))
        {
            errors["TextBody"] = Unbalanced;
        }

        return errors;
    }

    private const string Unbalanced =
        "Has {{ or }} that is not a placeholder. Write placeholders as {{name}}: a letter or _ first, then letters, digits or _.";

    private static string NameTaken(string siteId) => $"The site {siteId} already has a template with this name.";

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private Task AuditAsync(string action, MessageTemplate template, string caller, CancellationToken ct) =>
        audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), action, $"{template.SiteId}/{template.Name}", caller), ct);
}
