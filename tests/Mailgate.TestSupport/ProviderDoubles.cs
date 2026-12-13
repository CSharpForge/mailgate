using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;

namespace Mailgate.TestSupport;

/// <summary>The providers table in memory. Thread-safe. <see cref="Unreadable"/> makes a stored provider look like one whose secrets cannot be decrypted.</summary>
public sealed class InMemoryProviderStore : IProviderStore
{
    private readonly object _gate = new();
    private readonly List<ProviderSettings> _providers = [];

    public HashSet<string> Unreadable { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ProviderSettings> Providers
    {
        get
        {
            lock (_gate)
            {
                return _providers.ToList();
            }
        }
    }


    public Task<IReadOnlyList<StoredProvider>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<StoredProvider>>(_providers
                .Select((p, i) => Unreadable.Contains(p.Name)
                    ? new StoredProvider(p.Name, i, p.Quota, null, null, Readable: false, p.Domains)
                    : new StoredProvider(p.Name, i, p.Quota, new Dictionary<string, string>(p.Values), p.WebhookSecret, Readable: true, p.Domains))
                .ToList());
        }
    }

    public Task<bool> AddAsync(ProviderSettings provider, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_providers.Any(p => string.Equals(p.Name, provider.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(false);
            }

            _providers.Add(provider);
            return Task.FromResult(true);
        }
    }

    public Task UpdateAsync(ProviderSettings provider, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var index = _providers.FindIndex(p => string.Equals(p.Name, provider.Name, StringComparison.OrdinalIgnoreCase));
            _providers[index] = provider;
            Unreadable.Remove(provider.Name);
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string name, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _providers.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        return Task.CompletedTask;
    }

    public Task SetOrderAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var ordered = names.Select(n => _providers.Single(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
            _providers.Clear();
            _providers.AddRange(ordered);
        }

        return Task.CompletedTask;
    }

}

/// <summary>
/// A provider type for tests: one secret field <c>ApiKey</c> and one choice field <c>Region</c>. It refuses an API key of "refuse-me"
/// and a webhook secret of "refuse-me", and hands out <see cref="Sender"/> (a scripted provider) when it builds a sender.
/// </summary>
public sealed class FakeProviderAdapter(
    string name, bool hasWebhooks = true, ScriptedProvider? sender = null, Func<string, IWebhookReceiver>? receiver = null) : IProviderAdapter
{
    public const string Refused = "refuse-me";

    /// <summary>An API key the fake provider refuses when its keys are checked (PRV-021).</summary>
    public const string RefusedByProvider = "refused-by-provider";

    /// <summary>An API key whose check cannot reach the fake provider.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>The values of every key check, oldest first.</summary>
    public List<IReadOnlyDictionary<string, string>> KeyChecks { get; } = [];

    public Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        KeyChecks.Add(values);
        return Task.FromResult(values.GetValueOrDefault("ApiKey") switch
        {
            RefusedByProvider => KeyCheck.Refused("ApiKey", "Fake refused this key (HTTP 401)."),
            Unreachable => KeyCheck.Unreachable("Could not reach Fake (network error)."),
            _ => KeyCheck.Works,
        });
    }

    public string Name { get; } = name;

    public string DisplayName => "Fake " + Name;

    public IReadOnlyList<ProviderField> Fields { get; } =
    [
        new("ApiKey", "API key", Secret: true),
        new("Region", "Region", Secret: false, Choices: ["US", "EU"]),
    ];

    public QuotaPolicy SuggestedQuota { get; } = new(300, QuotaWindow.Daily);

    public bool HasWebhooks { get; } = hasWebhooks;

    public string? WebhookSecretHint => HasWebhooks ? "Any text." : null;

    public ScriptedProvider Sender { get; } = sender ?? new ScriptedProvider(name);

    /// <summary>The values of every sender built, newest last.</summary>
    public List<IReadOnlyDictionary<string, string>> Built { get; } = [];

    public IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values)
    {
        if (values.GetValueOrDefault("ApiKey") == Refused)
        {
            throw new ArgumentException("The fake provider refuses this API key.", nameof(values));
        }

        Built.Add(values);
        return Sender;
    }

    public IWebhookReceiver CreateReceiver(string secret) =>
        secret == Refused
            ? throw new ArgumentException("The fake provider refuses this webhook secret.", nameof(secret))
            : receiver?.Invoke(secret) ?? new StubWebhookReceiver(Name, secret);
}

/// <summary>A receiver that only remembers its provider and secret.</summary>
public sealed class StubWebhookReceiver(string provider, string secret) : IWebhookReceiver
{
    public string Provider { get; } = provider;

    public string Secret { get; } = secret;

    public WebhookOutcome Receive(WebhookRequest request) => new WebhookOutcome.Events([]);
}
