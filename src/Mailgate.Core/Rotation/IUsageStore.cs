namespace Mailgate.Core.Rotation;

/// <summary>Persists how much of each provider's quota has been used.</summary>
public interface IUsageStore
{
    Task<int> GetCountAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default);

    Task IncrementAsync(string provider, DateTimeOffset windowStart, CancellationToken ct = default);

    /// <summary>Until when the provider told us it is out of quota, or null if it did not.</summary>
    Task<DateTimeOffset?> GetExhaustedUntilAsync(string provider, CancellationToken ct = default);

    Task SetExhaustedUntilAsync(string provider, DateTimeOffset until, CancellationToken ct = default);
}
