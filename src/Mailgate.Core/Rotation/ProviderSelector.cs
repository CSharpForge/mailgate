namespace Mailgate.Core.Rotation;

/// <summary>
/// Chooses which provider sends the next message: the first one, in priority order, that still has free quota.
/// A provider that reports a quota error is skipped until its window resets. With no providers at all it chooses nothing and names
/// no reset time (the dispatcher then waits for one to be set up).
/// </summary>
public sealed class ProviderSelector : IProviderSelector
{
    private readonly IReadOnlyList<ProviderDefinition> _providers;
    private readonly IUsageStore _store;
    private readonly TimeProvider _time;

    public ProviderSelector(IReadOnlyList<ProviderDefinition> providers, IUsageStore store, TimeProvider time)
    {
        if (providers.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != providers.Count)
        {
            throw new ArgumentException("Provider names must be unique.", nameof(providers));
        }

        _providers = providers;
        _store = store;
        _time = time;
    }

    public Task<ProviderChoice> SelectAsync(CancellationToken ct = default) => SelectAsync(1, ct);

    /// <summary>This selector has no domain lists, so the From address does not narrow it (ROT-017 still applies).</summary>
    public Task<ProviderChoice> SelectForAsync(string? fromAddress, int recipients, CancellationToken ct = default) => SelectAsync(recipients, ct);

    /// <summary>The first provider with room for <paramref name="recipients"/> sends (ROT-017).</summary>
    public async Task<ProviderChoice> SelectAsync(int recipients, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(recipients, 1);
        var now = _time.GetUtcNow();
        DateTimeOffset? earliestReset = null;

        foreach (var provider in _providers)
        {
            if (provider.Quota.Limit is { } most && recipients > most)
            {
                // It can never take this message, so it gives no reset time to wait for.
                continue;
            }

            var availableAt = await AvailableAtAsync(provider, recipients, now, ct);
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

    public Task RecordSentAsync(string provider, CancellationToken ct = default) => RecordSentAsync(provider, 1, ct);

    public async Task RecordSentAsync(string provider, int recipients, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(recipients, 1);
        var definition = Find(provider);
        await _store.IncrementByAsync(definition.Name, definition.Quota.WindowStart(_time.GetUtcNow()), recipients, ct);
    }

    /// <summary>The provider rejected a send because its quota or rate limit is gone: skip it until its window resets.</summary>
    public async Task ReportQuotaExceededAsync(string provider, CancellationToken ct = default)
    {
        var definition = Find(provider);
        await _store.SetExhaustedUntilAsync(definition.Name, definition.Quota.WindowEnd(_time.GetUtcNow()), ct);
    }

    /// <summary>Null when the provider can send now, otherwise the time it can send again.</summary>
    private async Task<DateTimeOffset?> AvailableAtAsync(ProviderDefinition provider, int recipients, DateTimeOffset now, CancellationToken ct)
    {
        var exhaustedUntil = await _store.GetExhaustedUntilAsync(provider.Name, ct);
        if (exhaustedUntil is { } until && until > now)
        {
            return until;
        }

        var used = await _store.GetCountAsync(provider.Name, provider.Quota.WindowStart(now), ct);
        return provider.Quota.Limit is { } limit && used + recipients > limit ? provider.Quota.WindowEnd(now) : null;
    }

    private ProviderDefinition Find(string name) =>
        _providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown provider '{name}'.", nameof(name));
}
