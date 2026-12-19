using Mailgate.Core.Templates;

namespace Mailgate.TestSupport;

/// <summary>Templates in memory, with the store's unique (site, name) rule.</summary>
public sealed class InMemoryTemplateStore : ITemplateStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, MessageTemplate> _templates = [];

    public Task<IReadOnlyList<MessageTemplate>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<MessageTemplate>>(
                _templates.Values.OrderBy(t => t.SiteId, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal).ToList());
        }
    }

    public Task<MessageTemplate?> GetAsync(Guid id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_templates.GetValueOrDefault(id));
        }
    }

    public Task<MessageTemplate?> FindAsync(string siteId, string name, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_templates.Values.FirstOrDefault(t => Same(t, siteId, name)));
        }
    }

    public Task<bool> AddAsync(MessageTemplate template, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_templates.Values.Any(t => Same(t, template.SiteId, template.Name)))
            {
                return Task.FromResult(false);
            }

            _templates[template.Id] = template;
            return Task.FromResult(true);
        }
    }

    public Task<bool> UpdateAsync(MessageTemplate template, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_templates.TryGetValue(template.Id, out var current)
                || _templates.Values.Any(t => t.Id != template.Id && Same(t, current.SiteId, template.Name)))
            {
                return Task.FromResult(false);
            }

            _templates[template.Id] = template with { SiteId = current.SiteId };
            return Task.FromResult(true);
        }
    }

    public Task<bool> RemoveAsync(Guid id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_templates.Remove(id));
        }
    }

    private static bool Same(MessageTemplate t, string siteId, string name) =>
        string.Equals(t.SiteId, siteId, StringComparison.OrdinalIgnoreCase) && string.Equals(t.Name, name, StringComparison.Ordinal);
}
