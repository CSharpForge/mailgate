namespace Mailgate.Core.Rotation;

/// <summary>Persists how much of each provider's quota has been used.</summary>
public interface IUsageStore
{
    Task<int> GetCountAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default);

    Task IncrementAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default);

    /// <summary>Adds <paramref name="count"/> sends at once (ROT-018). Stores should do it in one step; this fallback adds them one by one.</summary>
    async Task IncrementByAsync(string provider, DateTimeOffset windowStart, int count, CancellationToken ct = default)
    {
        for (var i = 0; i < count; i++)
        {
            await IncrementAsync(provider, windowStart, ct);
        }
    }

    /// <summary>Until when the provider told us it is out of quota, or null if it did not.</summary>
    Task<DateTimeOffset?> GetExhaustedUntilAsync(string provider, CancellationToken ct = default);

    Task SetExhaustedUntilAsync(string provider, DateTimeOffset until, CancellationToken ct = default);
}
