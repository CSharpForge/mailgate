namespace Mailgate.Core.Rotation;

/// <summary>
/// Chooses which provider sends the next message: the first one, in priority order, that still has free quota.
/// A provider that reports a quota error is skipped until its window resets.
/// </summary>
public sealed class ProviderSelector : IProviderSelector
{
    private readonly IReadOnlyList<ProviderDefinition> _providers;
    private readonly IUsageStore _store;
    private readonly TimeProvider _time;

    public ProviderSelector(IReadOnlyList<ProviderDefinition> providers, IUsageStore store, TimeProvider time)
    {
        if (providers.Count == 0)
        {
            throw new ArgumentException("At least one provider is required.", nameof(providers));
        }

        if (providers.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != providers.Count)
        {
            throw new ArgumentException("Provider names must be unique.", nameof(providers));
        }

        _providers = providers;
        _store = store;
        _time = time;
    }

    public async Task<ProviderChoice> SelectAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        DateTimeOffset? earliestReset = null;

        foreach (var provider in _providers)
        {
            var availableAt = await AvailableAtAsync(provider, now, ct);
            if (availableAt is null)
            {
                return new ProviderChoice(provider, null);
            }

            if (earliestReset is null || availableAt < earliestReset)
            {
                earliestReset = availableAt;
            }
        }

        return new ProviderChoice(null, earliestReset);
    }

    public async Task RecordSentAsync(string provider, CancellationToken ct = default)
    {
        var definition = Find(provider);
        await _store.IncrementAsync(definition.Name, definition.Quota.WindowStart(_time.GetUtcNow()), ct);
    }

    /// <summary>The provider rejected a send because its quota or rate limit is gone: skip it until its window resets.</summary>
    public async Task ReportQuotaExceededAsync(string provider, CancellationToken ct = default)
    {
        var definition = Find(provider);
        await _store.SetExhaustedUntilAsync(definition.Name, definition.Quota.WindowEnd(_time.GetUtcNow()), ct);
    }

    /// <summary>Null when the provider can send now, otherwise the time it can send again.</summary>
    private async Task<DateTimeOffset?> AvailableAtAsync(ProviderDefinition provider, DateTimeOffset now, CancellationToken ct)
    {
        var exhaustedUntil = await _store.GetExhaustedUntilAsync(provider.Name, ct);
        if (exhaustedUntil is { } until && until > now)
        {
            return until;
        }

        var used = await _store.GetCountAsync(provider.Name, provider.Quota.WindowStart(now), ct);
        return used >= provider.Quota.Limit ? provider.Quota.WindowEnd(now) : null;
    }

    private ProviderDefinition Find(string name) =>
        _providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown provider '{name}'.", nameof(name));
}
