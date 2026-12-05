using Mailgate.Core.Rotation;

namespace Mailgate.TestSupport;

public sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Set(DateTimeOffset value) => _now = value;
}

public sealed class InMemoryUsageStore : IUsageStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Provider, DateTimeOffset WindowStart), int> _counts = new();
    private readonly Dictionary<string, DateTimeOffset> _exhaustedUntil = new();

    public Task<int> GetCountAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default) =>
        Task.FromResult(Locked(() => _counts.GetValueOrDefault((provider, windowStart))));

    public Task IncrementAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default)
    {
        Locked(() => _counts[(provider, windowStart)] = _counts.GetValueOrDefault((provider, windowStart)) + 1);
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> GetExhaustedUntilAsync(string provider, CancellationToken ct = default) =>
        Task.FromResult(Locked(() => _exhaustedUntil.TryGetValue(provider, out var until) ? (DateTimeOffset?)until : null));

    public Task SetExhaustedUntilAsync(string provider, DateTimeOffset until, CancellationToken ct = default)
    {
        Locked(() => _exhaustedUntil[provider] = until);
        return Task.CompletedTask;
    }

    private T Locked<T>(Func<T> action)
    {
        lock (_gate)
        {
            return action();
        }
    }
}
