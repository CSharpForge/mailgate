namespace Mailgate.Core.Templates;

/// <summary>A site's template (templates.md TPL-001): its subject and bodies hold <c>{{name}}</c> placeholders.</summary>
public sealed record MessageTemplate(
    Guid Id,
    string SiteId,
    string Name,
    string Subject,
    string? HtmlBody,
    string? TextBody,
    DateTimeOffset UpdatedAt);

/// <summary>Where templates are kept. A site's template names are unique within that site.</summary>
public interface ITemplateStore
{
    /// <summary>Every template, by site and then name.</summary>
    Task<IReadOnlyList<MessageTemplate>> ListAsync(CancellationToken ct = default);

    Task<MessageTemplate?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>The site's template with this name (exact, names are lower case), or null.</summary>
    Task<MessageTemplate?> FindAsync(string siteId, string name, CancellationToken ct = default);

    /// <summary>Stores a new template. False, storing nothing, when the site already has a template with its name.</summary>
    Task<bool> AddAsync(MessageTemplate template, CancellationToken ct = default);

    /// <summary>Replaces the name, subject, bodies and time of a template. False when it does not exist or its new name is taken.</summary>
    Task<bool> UpdateAsync(MessageTemplate template, CancellationToken ct = default);

    /// <summary>Removes a template. False when it does not exist.</summary>
    Task<bool> RemoveAsync(Guid id, CancellationToken ct = default);
}
