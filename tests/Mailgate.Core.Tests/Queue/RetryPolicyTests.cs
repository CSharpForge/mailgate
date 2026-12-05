using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Queue;

public class RetryPolicyTests
{
    private static RetryPolicy Policy(int maxAttempts = 5) =>
        new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30), maxAttempts);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    public void Delay_doubles_with_each_attempt(int attempts, int expectedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), Policy().DelayAfter(attempts));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(20)]
    [InlineData(1000)]
    public void Delay_never_exceeds_the_maximum(int attempts)
    {
        Assert.Equal(TimeSpan.FromMinutes(30), Policy().DelayAfter(attempts));
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    public void Retrying_stops_once_the_attempt_count_reaches_the_maximum(int attempts, bool exhausted)
    {
        Assert.Equal(exhausted, Policy(maxAttempts: 5).IsExhausted(attempts));
    }

    [Fact]
    public void Rejects_a_non_positive_base_delay()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy(TimeSpan.Zero, TimeSpan.FromMinutes(1), 3));
    }

    [Fact]
    public void Rejects_a_maximum_delay_below_the_base()
    {
        Assert.Throws<ArgumentException>(() => new RetryPolicy(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), 3));
    }

    [Fact]
    public void Rejects_fewer_than_one_attempt()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), 0));
    }
}
