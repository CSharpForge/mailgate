using Mailgate.Core.Rotation;

namespace Mailgate.Core.Admin;

/// <summary>What the providers page shows for one provider (ADM-023).</summary>
public sealed record ProviderStatus(
    string Name,
    QuotaWindow Window,
    int? Limit,
    int Used,
    DateTimeOffset WindowEnd,
    DateTimeOffset? ExhaustedUntil)
{
    public bool IsExhausted => ExhaustedUntil is not null;
}

/// <summary>Reads the quota state of each provider, in priority order. Read-only: it never changes a count or a mark.</summary>
public sealed class ProviderOverview(Func<IReadOnlyList<ProviderDefinition>> current, IUsageStore usage, TimeProvider time)
{
    public ProviderOverview(IReadOnlyList<ProviderDefinition> providers, IUsageStore usage, TimeProvider time)
        : this(() => providers, usage, time)
    {
    }

    public async Task<IReadOnlyList<ProviderStatus>> GetAsync(CancellationToken ct = default)
    {
        var providers = current();
        var now = time.GetUtcNow();
        var list = new List<ProviderStatus>(providers.Count);
        foreach (var provider in providers)
        {
            var used = await usage.GetCountAsync(provider.Name, provider.Quota.WindowStart(now), ct);
            var windowEnd = provider.Quota.WindowEnd(now);
            var marked = await usage.GetExhaustedUntilAsync(provider.Name, ct);

            // A mark that has passed says nothing. A used-up allowance means exhausted until the window ends, as the selector sees it.
            DateTimeOffset? exhaustedUntil = marked is { } until && until > now
                ? until
                : provider.Quota.Limit is { } limit && used >= limit ? windowEnd : null;

            list.Add(new ProviderStatus(provider.Name, provider.Quota.Window, provider.Quota.Limit, used, windowEnd, exhaustedUntil));
        }

        return list;
    }
}
