using Mailgate.Core.Rotation;

namespace Mailgate.Core.Tests.Rotation;

internal sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Set(DateTimeOffset value) => _now = value;
}

internal sealed class InMemoryUsageStore : IUsageStore
{
    private readonly Dictionary<(string Provider, DateTimeOffset WindowStart), int> _counts = new();
    private readonly Dictionary<string, DateTimeOffset> _exhaustedUntil = new();

    public Task<int> GetCountAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default) =>
        Task.FromResult(_counts.GetValueOrDefault((provider, windowStart)));

    public Task IncrementAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default)
    {
        _counts[(provider, windowStart)] = _counts.GetValueOrDefault((provider, windowStart)) + 1;
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> GetExhaustedUntilAsync(string provider, CancellationToken ct = default) =>
        Task.FromResult<DateTimeOffset?>(_exhaustedUntil.TryGetValue(provider, out var until) ? until : null);

    public Task SetExhaustedUntilAsync(string provider, DateTimeOffset until, CancellationToken ct = default)
    {
        _exhaustedUntil[provider] = until;
        return Task.CompletedTask;
    }
}
