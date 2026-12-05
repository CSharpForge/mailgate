using Mailgate.Core.Admin;
using Mailgate.TestSupport;

namespace Mailgate.Core.Tests.Admin;

public class AttemptLimiterTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static (AttemptLimiter Limiter, FakeTime Time) Create(int max = 3, int windowMinutes = 15)
    {
        var time = new FakeTime(Start);
        return (new AttemptLimiter(max, TimeSpan.FromMinutes(windowMinutes), time), time);
    }

    [Fact]
    public void Nobody_is_blocked_before_any_failure()
    {
        var (limiter, _) = Create();

        Assert.False(limiter.IsBlocked("10.0.0.1"));
    }

    [Fact]
    public void A_caller_is_blocked_after_the_allowed_number_of_failures_and_not_before()
    {
        var (limiter, _) = Create(max: 3);

        limiter.RecordFailure("10.0.0.1");
        limiter.RecordFailure("10.0.0.1");
        Assert.False(limiter.IsBlocked("10.0.0.1"));

        limiter.RecordFailure("10.0.0.1");
        Assert.True(limiter.IsBlocked("10.0.0.1"));
    }

    [Fact]
    public void One_callers_failures_do_not_block_another()
    {
        var (limiter, _) = Create(max: 2);

        limiter.RecordFailure("10.0.0.1");
        limiter.RecordFailure("10.0.0.1");

        Assert.True(limiter.IsBlocked("10.0.0.1"));
        Assert.False(limiter.IsBlocked("10.0.0.2"));
    }

    [Fact]
    public void Failures_expire_after_the_window_so_the_block_lifts()
    {
        var (limiter, time) = Create(max: 2, windowMinutes: 15);
        limiter.RecordFailure("10.0.0.1");
        limiter.RecordFailure("10.0.0.1");
        Assert.True(limiter.IsBlocked("10.0.0.1"));

        time.Set(Start.AddMinutes(14));
        Assert.True(limiter.IsBlocked("10.0.0.1"));

        time.Set(Start.AddMinutes(15).AddSeconds(1));
        Assert.False(limiter.IsBlocked("10.0.0.1"));
    }

    [Fact]
    public void A_failure_while_blocked_does_not_extend_the_block()
    {
        var (limiter, time) = Create(max: 2, windowMinutes: 15);
        limiter.RecordFailure("10.0.0.1");
        limiter.RecordFailure("10.0.0.1");

        time.Set(Start.AddMinutes(10));
        limiter.RecordFailure("10.0.0.1");

        time.Set(Start.AddMinutes(16));
        Assert.False(limiter.IsBlocked("10.0.0.1"));
    }

    [Fact]
    public void Clearing_a_caller_lifts_the_block_at_once()
    {
        var (limiter, _) = Create(max: 1);
        limiter.RecordFailure("10.0.0.1");
        Assert.True(limiter.IsBlocked("10.0.0.1"));

        limiter.Clear("10.0.0.1");

        Assert.False(limiter.IsBlocked("10.0.0.1"));
    }

    [Fact]
    public async Task Many_failures_at_the_same_moment_are_counted_without_loss()
    {
        var (limiter, _) = Create(max: 1000);

        await Task.WhenAll(Enumerable.Range(0, 999).Select(_ => Task.Run(() => limiter.RecordFailure("10.0.0.1"))));
        Assert.False(limiter.IsBlocked("10.0.0.1"));

        limiter.RecordFailure("10.0.0.1");
        Assert.True(limiter.IsBlocked("10.0.0.1"));
    }

    [Theory]
    [InlineData(0, 15)]
    [InlineData(3, 0)]
    public void Rejects_a_limit_or_window_below_one(int max, int minutes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AttemptLimiter(max, TimeSpan.FromMinutes(minutes), TimeProvider.System));
    }
}
