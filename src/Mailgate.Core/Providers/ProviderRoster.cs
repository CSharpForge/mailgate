using Mailgate.Core.Alerts;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;

namespace Mailgate.Core.Providers;

/// <summary>Finds the sender for a provider name; null when there is none.</summary>
public interface IEmailProviderSource
{
    IEmailProvider? Find(string name);
}

/// <summary>A fixed set of senders (tests, and the original constructor of the dispatcher).</summary>
public sealed class FixedEmailProviderSource(IEnumerable<IEmailProvider> providers) : IEmailProviderSource
{
    private readonly Dictionary<string, IEmailProvider> _providers = providers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    public IEmailProvider? Find(string name) => _providers.GetValueOrDefault(name);
}

/// <summary>
/// What the providers are right now: the rotation in order, a sender and (when it has a secret) a webhook receiver per
/// usable provider, the sending domains of each usable provider (empty for any domain), and the names of stored providers that could not
/// be used.
/// </summary>
public sealed record ProviderSnapshot(
    IReadOnlyList<ProviderDefinition> Rotation,
    IReadOnlyDictionary<string, IEmailProvider> Senders,
    IReadOnlyDictionary<string, IWebhookReceiver> Receivers,
    IReadOnlyDictionary<string, string> Problems,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Domains)
{
    public static ProviderSnapshot Empty { get; } = new(
        [],
        new Dictionary<string, IEmailProvider>(),
        new Dictionary<string, IWebhookReceiver>(),
        new Dictionary<string, string>(),
        new Dictionary<string, IReadOnlyList<string>>());
}

/// <summary>
/// The providers as rotation and webhooks use them: a snapshot of the store, built with the adapters and replaced as a whole by
/// <see cref="RefreshAsync"/>, which is called at start and after every change made in the admin interface (PRV-010). A stored provider
/// that cannot be used (unreadable secrets, no adapter, values the adapter refuses) is left out and named in <see cref="ProviderSnapshot.Problems"/>
/// with a reason that never contains a value (PRV-014).
/// </summary>
public sealed class ProviderRoster(IProviderStore store, IEnumerable<IProviderAdapter> adapters, IAlertSink? alerts = null) : IEmailProviderSource
{
    private readonly IReadOnlyDictionary<string, IProviderAdapter> _adapters =
        adapters.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

    private volatile ProviderSnapshot _current = ProviderSnapshot.Empty;

    public ProviderSnapshot Current => _current;

    public IEmailProvider? Find(string name) => _current.Senders.GetValueOrDefault(name);

    public IWebhookReceiver? FindReceiver(string name) => _current.Receivers.GetValueOrDefault(name);

    public async Task<ProviderSnapshot> RefreshAsync(CancellationToken ct = default)
    {
        var stored = await store.ListAsync(ct);

        var rotation = new List<ProviderDefinition>();
        var senders = new Dictionary<string, IEmailProvider>(StringComparer.OrdinalIgnoreCase);
        var receivers = new Dictionary<string, IWebhookReceiver>(StringComparer.OrdinalIgnoreCase);
        var problems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var domains = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in stored)
        {
            if (!_adapters.TryGetValue(provider.Name, out var adapter))
            {
                problems[provider.Name] = "No adapter exists for this provider.";
                continue;
            }

            if (!provider.Readable || provider.Values is null)
            {
                problems[provider.Name] = "Its stored keys cannot be decrypted (was Mailgate:Secrets:Key changed?). Enter them again.";
                continue;
            }

            try
            {
                senders[provider.Name] = adapter.CreateSender(provider.Values);
                if (adapter.HasWebhooks && !string.IsNullOrEmpty(provider.WebhookSecret))
                {
                    receivers[provider.Name] = adapter.CreateReceiver(provider.WebhookSecret);
                }

                rotation.Add(new ProviderDefinition(provider.Name, provider.Quota));
                domains[provider.Name] = provider.Domains ?? [];
            }
            catch (ArgumentException)
            {
                // The adapter's message may quote what it refused, so it is not kept: the reason names the provider only.
                senders.Remove(provider.Name);
                problems[provider.Name] = "The adapter refused its stored values. Enter them again.";
            }
        }

        // ALR-005: a provider left out of rotation is reported (the throttle keeps repeats down).
        foreach (var (name, reason) in problems)
        {
            (alerts ?? NullAlertSink.Instance).Raise(new Alert(
                AlertKind.ProviderLeftOut,
                "left-out:" + name,
                name + " is not used",
                $"**{name}** is left out of rotation: {reason} See the Providers page."));
        }

        var snapshot = new ProviderSnapshot(rotation, senders, receivers, problems, domains);
        _current = snapshot;
        return snapshot;
    }
}

/// <summary>
/// Rotation over whatever the roster holds at the moment of each call (ROT rules, via <see cref="ProviderSelector"/>). A send or quota
/// report for a provider that was removed in the meantime is ignored rather than failing a message that was already sent.
/// <see cref="SelectForAsync"/> first narrows the rotation to the providers that may send for the message's domain (ROT-015, ROT-016)
/// and puts those that serve the fewest domains first (ROT-019); the selector itself is unchanged.
/// </summary>
public sealed class RosterProviderSelector(ProviderRoster roster, IUsageStore usage, TimeProvider time) : IProviderSelector
{
    public Task<ProviderChoice> SelectAsync(CancellationToken ct = default) => Selector().SelectAsync(ct);

    public Task<ProviderChoice> SelectForAsync(string? fromAddress, CancellationToken ct = default) => SelectForAsync(fromAddress, 1, ct);

    public Task<ProviderChoice> SelectForAsync(string? fromAddress, int recipients, CancellationToken ct = default)
    {
        var snapshot = roster.Current;
        var allowed = snapshot.Rotation
            .Where(p => SendingDomains.Allows(snapshot.Domains.GetValueOrDefault(p.Name), fromAddress))
            .OrderBy(p => DomainsServed(snapshot, p.Name)) // stable: equal counts keep the configured order
            .ToList();
        return new ProviderSelector(allowed, usage, time).SelectAsync(recipients, ct);
    }

    public Task RecordSentAsync(string provider, CancellationToken ct = default) => RecordSentAsync(provider, 1, ct);

    public Task RecordSentAsync(string provider, int recipients, CancellationToken ct = default) =>
        Known(provider) ? Selector().RecordSentAsync(provider, recipients, ct) : Task.CompletedTask;

    public Task ReportQuotaExceededAsync(string provider, CancellationToken ct = default) =>
        Known(provider) ? Selector().ReportQuotaExceededAsync(provider, ct) : Task.CompletedTask;

    private ProviderSelector Selector() => new(roster.Current.Rotation, usage, time);

    /// <summary>ROT-019: how many domains a provider serves; one without sending domains serves every domain.</summary>
    private static int DomainsServed(ProviderSnapshot snapshot, string provider) =>
        snapshot.Domains.GetValueOrDefault(provider) is { Count: > 0 } domains ? domains.Count : int.MaxValue;

    private bool Known(string provider) =>
        roster.Current.Rotation.Any(p => string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase));
}
