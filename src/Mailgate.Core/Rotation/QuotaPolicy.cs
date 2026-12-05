namespace Mailgate.Core.Rotation;

public enum QuotaWindow
{
    Daily,
    Monthly,
}

/// <summary>A free-tier allowance: how many messages per window. Windows reset at UTC boundaries.</summary>
public sealed record QuotaPolicy
{
    public QuotaPolicy(int limit, QuotaWindow window)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        Limit = limit;
        Window = window;
    }

    public int Limit { get; }

    public QuotaWindow Window { get; }

    public DateTimeOffset WindowStart(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return Window switch
        {
            QuotaWindow.Daily => new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero),
            QuotaWindow.Monthly => new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero),
            _ => throw new InvalidOperationException($"Unknown window {Window}."),
        };
    }

    public DateTimeOffset WindowEnd(DateTimeOffset now)
    {
        var start = WindowStart(now);
        return Window == QuotaWindow.Daily ? start.AddDays(1) : start.AddMonths(1);
    }
}
