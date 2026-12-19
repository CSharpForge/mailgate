namespace Mailgate.Core.Rotation;

public enum QuotaWindow
{
    Daily,
    Monthly,

    /// <summary>Resets at the start of every UTC hour (ROT-020).</summary>
    Hourly,
}

/// <summary>
/// A free-tier allowance: how many messages per window, or no limit (null), in which case the provider is used until it reports that its own
/// limit is reached and the window only says how long to skip it then (ROT-014). Windows reset at UTC boundaries: the hour, the day or
/// the first of the month.
/// </summary>
public sealed record QuotaPolicy
{
    public QuotaPolicy(int? limit, QuotaWindow window)
    {
        if (limit is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(limit));
        }

        Limit = limit;
        Window = window;
    }

    public int? Limit { get; }

    public bool HasLimit => Limit is not null;

    public QuotaWindow Window { get; }

    public DateTimeOffset WindowStart(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return Window switch
        {
            QuotaWindow.Hourly => new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero),
            QuotaWindow.Daily => new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero),
            QuotaWindow.Monthly => new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero),
            _ => throw new InvalidOperationException($"Unknown window {Window}."),
        };
    }

    public DateTimeOffset WindowEnd(DateTimeOffset now)
    {
        var start = WindowStart(now);
        return Window switch
        {
            QuotaWindow.Hourly => start.AddHours(1),
            QuotaWindow.Daily => start.AddDays(1),
            _ => start.AddMonths(1),
        };
    }
}
