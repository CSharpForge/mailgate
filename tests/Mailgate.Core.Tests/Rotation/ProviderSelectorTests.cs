using Mailgate.Core.Rotation;

namespace Mailgate.Core.Tests.Rotation;

public class ProviderSelectorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTime _time = new(Start);
    private readonly InMemoryUsageStore _store = new();

    private ProviderSelector Create(params ProviderDefinition[] providers) =>
        new(providers, _store, _time);

    private static ProviderDefinition Daily(string name, int limit) =>
        new(name, new QuotaPolicy(limit, QuotaWindow.Daily));

    private static ProviderDefinition Monthly(string name, int limit) =>
        new(name, new QuotaPolicy(limit, QuotaWindow.Monthly));

    [Fact]
    public async Task Picks_the_first_provider_while_it_has_budget()
    {
        var selector = Create(Daily("brevo", 2), Daily("mailjet", 2));

        var choice = await selector.SelectAsync();

        Assert.Equal("brevo", choice.Provider?.Name);
    }

    [Fact]
    public async Task Moves_to_the_next_provider_when_the_first_is_used_up()
    {
        var selector = Create(Daily("brevo", 2), Daily("mailjet", 2));

        await selector.RecordSentAsync("brevo");
        await selector.RecordSentAsync("brevo");
        var choice = await selector.SelectAsync();

        Assert.Equal("mailjet", choice.Provider?.Name);
    }

    [Fact]
    public async Task Stays_on_a_provider_until_the_last_message_of_its_budget()
    {
        var selector = Create(Daily("brevo", 2), Daily("mailjet", 2));

        await selector.RecordSentAsync("brevo");
        var choice = await selector.SelectAsync();

        Assert.Equal("brevo", choice.Provider?.Name);
    }

    [Fact]
    public async Task Returns_to_the_first_provider_after_the_daily_reset()
    {
        var selector = Create(Daily("brevo", 1), Daily("mailjet", 1));
        await selector.RecordSentAsync("brevo");

        _time.Set(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));
        var choice = await selector.SelectAsync();

        Assert.Equal("brevo", choice.Provider?.Name);
    }

    [Fact]
    public async Task Stays_off_a_provider_for_the_rest_of_the_day_when_not_yet_reset()
    {
        var selector = Create(Daily("brevo", 1), Daily("mailjet", 1));
        await selector.RecordSentAsync("brevo");

        _time.Set(new DateTimeOffset(2026, 12, 4, 23, 59, 59, TimeSpan.Zero));
        var choice = await selector.SelectAsync();

        Assert.Equal("mailjet", choice.Provider?.Name);
    }

    private static ProviderDefinition Hourly(string name, int limit) =>
        new(name, new QuotaPolicy(limit, QuotaWindow.Hourly));

    // ROT-020: an hourly quota resets at the start of every UTC hour.
    [Fact]
    public async Task Hourly_quota_resets_at_the_start_of_the_next_utc_hour()
    {
        var selector = Create(Hourly("sendpulse", 2));
        _time.Set(new DateTimeOffset(2026, 12, 4, 10, 15, 0, TimeSpan.Zero));
        await selector.RecordSentAsync("sendpulse");
        await selector.RecordSentAsync("sendpulse");

        _time.Set(new DateTimeOffset(2026, 12, 4, 10, 59, 59, TimeSpan.Zero));
        var waiting = await selector.SelectAsync();
        Assert.Null(waiting.Provider);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero), waiting.NextAvailableAt);

        _time.Set(new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero));
        Assert.Equal("sendpulse", (await selector.SelectAsync()).Provider?.Name);
    }

    [Fact]
    public async Task A_quota_error_from_an_hourly_provider_skips_it_only_until_the_hour_ends()
    {
        var selector = Create(Hourly("sendpulse", 50), Daily("mailjet", 200));
        _time.Set(new DateTimeOffset(2026, 12, 4, 10, 20, 0, TimeSpan.Zero));

        await selector.ReportQuotaExceededAsync("sendpulse");
        Assert.Equal("mailjet", (await selector.SelectAsync()).Provider?.Name);

        _time.Set(new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero));
        Assert.Equal("sendpulse", (await selector.SelectAsync()).Provider?.Name);
    }

    [Fact]
    public void An_hourly_window_starts_on_the_utc_hour_even_for_a_time_given_in_another_zone()
    {
        var policy = new QuotaPolicy(50, QuotaWindow.Hourly);
        var now = new DateTimeOffset(2026, 12, 4, 5, 45, 30, TimeSpan.FromHours(-5)); // 10:45:30 UTC

        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), policy.WindowStart(now));
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero), policy.WindowEnd(now));
    }

    [Fact]
    public async Task Monthly_quota_resets_on_the_first_of_the_next_month()
    {
        var selector = Create(Monthly("resend", 1));
        await selector.RecordSentAsync("resend");

        _time.Set(new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero));
        Assert.Null((await selector.SelectAsync()).Provider);

        _time.Set(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal("resend", (await selector.SelectAsync()).Provider?.Name);
    }

    [Fact]
    public async Task A_quota_error_from_the_provider_skips_it_until_its_window_resets()
    {
        var selector = Create(Daily("brevo", 300), Daily("mailjet", 200));

        await selector.ReportQuotaExceededAsync("brevo");

        Assert.Equal("mailjet", (await selector.SelectAsync()).Provider?.Name);

        _time.Set(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal("brevo", (await selector.SelectAsync()).Provider?.Name);
    }

    [Fact]
    public async Task Reports_no_provider_and_the_earliest_reset_when_everything_is_used_up()
    {
        var selector = Create(Daily("brevo", 1), Monthly("resend", 1));
        await selector.RecordSentAsync("brevo");
        await selector.RecordSentAsync("resend");

        var choice = await selector.SelectAsync();

        Assert.Null(choice.Provider);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero), choice.NextAvailableAt);
    }

    [Fact]
    public async Task Usage_is_counted_per_provider()
    {
        var selector = Create(Daily("brevo", 1), Daily("mailjet", 5));

        await selector.RecordSentAsync("mailjet");
        await selector.RecordSentAsync("mailjet");

        Assert.Equal("brevo", (await selector.SelectAsync()).Provider?.Name);
    }

    [Fact]
    public async Task With_no_providers_chooses_nothing_and_names_no_reset_time()
    {
        var choice = await Create().SelectAsync();

        Assert.Null(choice.Provider);
        Assert.Null(choice.NextAvailableAt);
    }

    [Fact]
    public void Rejects_duplicate_provider_names()
    {
        Assert.Throws<ArgumentException>(() => Create(Daily("brevo", 1), Daily("brevo", 2)));
    }

    [Fact]
    public async Task Recording_a_send_for_an_unknown_provider_fails()
    {
        var selector = Create(Daily("brevo", 1));

        await Assert.ThrowsAsync<ArgumentException>(() => selector.RecordSentAsync("nope"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Rejects_a_non_positive_limit(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new QuotaPolicy(limit, QuotaWindow.Daily));
    }

    [Fact]
    public async Task A_provider_without_a_limit_stays_available_and_its_sends_are_counted()
    {
        var selector = Create(new ProviderDefinition("smtp", new QuotaPolicy(null, QuotaWindow.Daily)), Daily("brevo", 1));

        for (var i = 0; i < 5000; i++)
        {
            await selector.RecordSentAsync("smtp");
        }

        Assert.Equal("smtp", (await selector.SelectAsync()).Provider?.Name);
        Assert.Equal(5000, await _store.GetCountAsync("smtp", new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task A_provider_without_a_limit_is_skipped_after_a_limit_reply_until_its_window_ends()
    {
        var selector = Create(new ProviderDefinition("smtp", new QuotaPolicy(null, QuotaWindow.Daily)), Daily("brevo", 5));

        await selector.ReportQuotaExceededAsync("smtp");
        Assert.Equal("brevo", (await selector.SelectAsync()).Provider?.Name);

        _time.Set(new DateTimeOffset(2026, 12, 5, 0, 0, 1, TimeSpan.Zero));
        Assert.Equal("smtp", (await selector.SelectAsync()).Provider?.Name);
    }

    [Fact]
    public void No_limit_is_allowed_and_says_so()
    {
        Assert.Null(new QuotaPolicy(null, QuotaWindow.Monthly).Limit);
        Assert.False(new QuotaPolicy(null, QuotaWindow.Monthly).HasLimit);
        Assert.True(new QuotaPolicy(1, QuotaWindow.Monthly).HasLimit);
    }

    // ROT-017: a message counts once per recipient.
    [Fact]
    public async Task A_provider_is_chosen_only_when_all_recipients_fit_its_budget_and_each_one_is_counted()
    {
        var selector = Create(Daily("brevo", 10), Daily("mailjet", 100));

        await selector.RecordSentAsync("brevo", 7);

        Assert.Equal(7, await _store.GetCountAsync("brevo", Day));
        Assert.Equal("brevo", (await selector.SelectAsync(3)).Provider?.Name);
        Assert.Equal("mailjet", (await selector.SelectAsync(4)).Provider?.Name);
    }

    [Fact]
    public async Task A_provider_whose_limit_is_below_the_recipients_is_left_out_without_a_reset_time()
    {
        var selector = Create(Daily("brevo", 5));

        var choice = await selector.SelectAsync(6);

        Assert.Null(choice.Provider);
        Assert.Null(choice.NextAvailableAt);
    }

    [Fact]
    public async Task A_provider_that_is_full_for_now_still_names_its_reset_time()
    {
        var selector = Create(Daily("brevo", 5));
        await selector.RecordSentAsync("brevo", 3);

        var choice = await selector.SelectAsync(3);

        Assert.Null(choice.Provider);
        Assert.Equal(Day.AddDays(1), choice.NextAvailableAt);
    }
}
