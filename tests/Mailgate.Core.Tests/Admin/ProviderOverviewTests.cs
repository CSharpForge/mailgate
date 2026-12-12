using Mailgate.Core.Admin;
using Mailgate.Core.Rotation;
using Mailgate.TestSupport;

namespace Mailgate.Core.Tests.Admin;

/// <summary>ADM-023: per provider, in priority order, what the current window holds and whether it is marked exhausted.</summary>
public class ProviderOverviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 30, 0, TimeSpan.Zero);

    private readonly InMemoryUsageStore _usage = new();
    private readonly FakeTime _time = new(Now);

    private ProviderOverview Create(params ProviderDefinition[] providers) => new(providers, _usage, _time);

    private static ProviderDefinition Daily(string name, int limit) => new(name, new QuotaPolicy(limit, QuotaWindow.Daily));

    private static ProviderDefinition Monthly(string name, int limit) => new(name, new QuotaPolicy(limit, QuotaWindow.Monthly));

    [Fact]
    public async Task Lists_the_providers_in_priority_order_with_limit_window_and_window_end()
    {
        var overview = Create(Daily("first", 300), Monthly("second", 6000));

        var list = await overview.GetAsync();

        Assert.Equal(["first", "second"], list.Select(p => p.Name).ToList());
        Assert.Equal((300, QuotaWindow.Daily, new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)), (list[0].Limit, list[0].Window, list[0].WindowEnd));
        Assert.Equal((6000, QuotaWindow.Monthly, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)), (list[1].Limit, list[1].Window, list[1].WindowEnd));
    }

    [Fact]
    public async Task Counts_only_the_messages_of_the_current_window()
    {
        var overview = Create(Daily("first", 300));
        await _usage.IncrementAsync("first", new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
        await _usage.IncrementAsync("first", new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));
        await _usage.IncrementAsync("first", new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));

        var provider = Assert.Single(await overview.GetAsync());

        Assert.Equal(2, provider.Used);
    }

    [Fact]
    public async Task A_provider_with_no_sends_has_used_zero_and_is_not_exhausted()
    {
        var provider = Assert.Single(await Create(Daily("first", 300)).GetAsync());

        Assert.Equal(0, provider.Used);
        Assert.Null(provider.ExhaustedUntil);
        Assert.False(provider.IsExhausted);
    }

    [Fact]
    public async Task Shows_until_when_a_provider_is_marked_exhausted()
    {
        var until = Now.AddHours(5);
        await _usage.SetExhaustedUntilAsync("first", until);

        var provider = Assert.Single(await Create(Daily("first", 300)).GetAsync());

        Assert.Equal(until, provider.ExhaustedUntil);
        Assert.True(provider.IsExhausted);
    }

    [Fact]
    public async Task A_mark_that_has_passed_is_not_shown()
    {
        await _usage.SetExhaustedUntilAsync("first", Now.AddMinutes(-1));

        var provider = Assert.Single(await Create(Daily("first", 300)).GetAsync());

        Assert.Null(provider.ExhaustedUntil);
        Assert.False(provider.IsExhausted);
    }

    [Fact]
    public async Task A_provider_that_used_its_whole_limit_counts_as_exhausted_until_the_window_ends()
    {
        for (var i = 0; i < 3; i++)
        {
            await _usage.IncrementAsync("first", new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));
        }

        var provider = Assert.Single(await Create(Daily("first", 3)).GetAsync());

        Assert.True(provider.IsExhausted);
        Assert.Equal(provider.WindowEnd, provider.ExhaustedUntil);
    }

    [Fact]
    public async Task A_provider_without_a_limit_shows_its_use_and_is_never_out_of_quota_on_its_count()
    {
        var overview = Create(new ProviderDefinition("smtp", new QuotaPolicy(null, QuotaWindow.Daily)));
        for (var i = 0; i < 900; i++)
        {
            await _usage.IncrementAsync("smtp", new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));
        }

        var status = Assert.Single(await overview.GetAsync());

        Assert.Null(status.Limit);
        Assert.Equal(900, status.Used);
        Assert.False(status.IsExhausted);
    }
}
