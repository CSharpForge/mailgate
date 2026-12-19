using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;

namespace Mailgate.Core.Tests.Providers;

/// <summary>PRV-014, PRV-016 and the roster that rotation and webhooks read.</summary>
public class ProviderRosterTests
{
    private readonly InMemoryProviderStore _store = new();
    private readonly FakeProviderAdapter _alpha = new("alpha");
    private readonly FakeProviderAdapter _beta = new("beta", hasWebhooks: false);

    private ProviderRoster Roster() => new(_store, [_alpha, _beta]);

    private static ProviderSettings Settings(string name, string? webhookSecret = null, int limit = 100) =>
        new(name, new QuotaPolicy(limit, QuotaWindow.Daily), new Dictionary<string, string> { ["ApiKey"] = "k-" + name, ["Region"] = "US" }, webhookSecret);

    [Fact]
    public async Task Is_empty_before_anything_is_set_up()
    {
        var snapshot = await Roster().RefreshAsync();

        Assert.Empty(snapshot.Rotation);
        Assert.Empty(snapshot.Senders);
    }

    [Fact]
    public async Task Builds_each_stored_provider_in_order()
    {
        await _store.AddAsync(Settings("beta", limit: 7));
        await _store.AddAsync(Settings("alpha"));

        var snapshot = await Roster().RefreshAsync();

        Assert.Equal(["beta", "alpha"], snapshot.Rotation.Select(p => p.Name));
        Assert.Equal(7, snapshot.Rotation[0].Quota.Limit);
        Assert.Same(_alpha.Sender, snapshot.Senders["alpha"]);
        Assert.Equal("k-alpha", _alpha.Built.Single()["ApiKey"]);
    }

    [Fact]
    public async Task A_webhook_receiver_exists_only_for_a_provider_with_webhooks_and_a_secret()
    {
        await _store.AddAsync(Settings("alpha", webhookSecret: "s3cret"));
        await _store.AddAsync(Settings("beta", webhookSecret: "ignored"));
        var roster = Roster();

        await roster.RefreshAsync();

        Assert.Equal("s3cret", Assert.IsType<StubWebhookReceiver>(roster.FindReceiver("ALPHA")).Secret);
        Assert.Null(roster.FindReceiver("beta"));
        Assert.Null(roster.FindReceiver("nope"));
    }

    [Fact]
    public async Task A_provider_whose_secrets_cannot_be_read_is_left_out_and_named_without_any_value()
    {
        await _store.AddAsync(Settings("alpha", webhookSecret: "s3cret"));
        await _store.AddAsync(Settings("beta"));
        _store.Unreadable.Add("alpha");
        var roster = Roster();

        var snapshot = await roster.RefreshAsync();

        Assert.Equal(["beta"], snapshot.Rotation.Select(p => p.Name));
        Assert.Null(roster.Find("alpha"));
        Assert.Null(roster.FindReceiver("alpha"));
        Assert.Contains("decrypted", snapshot.Problems["alpha"]);
    }

    [Fact]
    public async Task A_provider_without_an_adapter_or_whose_values_the_adapter_refuses_is_left_out()
    {
        await _store.AddAsync(Settings("gone"));
        await _store.AddAsync(new ProviderSettings("alpha", new QuotaPolicy(1, QuotaWindow.Daily),
            new Dictionary<string, string> { ["ApiKey"] = FakeProviderAdapter.Refused, ["Region"] = "US" }, null));

        var snapshot = await Roster().RefreshAsync();

        Assert.Empty(snapshot.Rotation);
        Assert.Equal(["alpha", "gone"], snapshot.Problems.Keys.Order());
        Assert.DoesNotContain(FakeProviderAdapter.Refused, string.Join(" ", snapshot.Problems.Values));
    }

    [Fact]
    public async Task Providers_are_used_without_any_shared_from_address()
    {
        await _store.AddAsync(Settings("alpha"));

        var snapshot = await Roster().RefreshAsync();

        Assert.Equal(["alpha"], snapshot.Rotation.Select(p => p.Name));
        Assert.Empty(snapshot.Problems);
    }

    [Fact]
    public async Task The_selector_follows_the_roster_and_ignores_reports_for_a_removed_provider()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
        var usage = new InMemoryUsageStore();
        var roster = Roster();
        var selector = new RosterProviderSelector(roster, usage, time);

        Assert.Null((await selector.SelectAsync()).Provider);

        await _store.AddAsync(Settings("alpha"));
        await roster.RefreshAsync();
        Assert.Equal("alpha", (await selector.SelectAsync()).Provider?.Name);

        await _store.RemoveAsync("alpha");
        await roster.RefreshAsync();
        await selector.RecordSentAsync("alpha");
        await selector.ReportQuotaExceededAsync("alpha");
        Assert.Null((await selector.SelectAsync()).Provider);
    }


    // ROT-015, ROT-016: a provider with sending domains is chosen only for messages from those domains.
    private static ProviderSettings ForDomains(string name, int limit, params string[] domains) =>
        Settings(name, limit: limit) with { Domains = domains };

    private async Task<RosterProviderSelector> DomainSelectorAsync(InMemoryUsageStore usage, FakeTime time)
    {
        var roster = Roster();
        await roster.RefreshAsync();
        return new RosterProviderSelector(roster, usage, time);
    }

    [Fact]
    public async Task A_provider_with_sending_domains_is_chosen_only_for_a_from_address_on_one_of_them()
    {
        await _store.AddAsync(ForDomains("alpha", 100, "alpha-site.test"));
        await _store.AddAsync(ForDomains("beta", 100, "beta-site.test", "other.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Equal("alpha", (await selector.SelectForAsync("support@Alpha-Site.TEST")).Provider?.Name);
        Assert.Equal("beta", (await selector.SelectForAsync("no-reply@beta-site.test")).Provider?.Name);
        Assert.Null((await selector.SelectForAsync("no-reply@mail.alpha-site.test")).Provider);
    }

    [Fact]
    public async Task A_message_without_a_from_address_goes_only_to_a_provider_without_sending_domains()
    {
        await _store.AddAsync(ForDomains("alpha", 100, "alpha-site.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Null((await selector.SelectForAsync(null)).Provider);
    }

    // ROT-015: a provider without sending domains is kept for later and sends for nothing.
    [Fact]
    public async Task A_provider_without_sending_domains_is_never_chosen()
    {
        await _store.AddAsync(Settings("alpha"));
        await _store.AddAsync(ForDomains("beta", 100, "beta-site.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Equal("beta", (await selector.SelectForAsync("no-reply@beta-site.test")).Provider?.Name);
        var none = await selector.SelectForAsync("someone@anywhere.test");
        Assert.Null(none.Provider);
        Assert.Null(none.NextAvailableAt);
    }

    // ROT-019: the providers serving the fewest domains go first; the configured order breaks ties.
    [Fact]
    public async Task The_provider_with_the_fewest_sending_domains_is_tried_first_whatever_the_configured_order()
    {
        await _store.AddAsync(ForDomains("alpha", 100, "shared.test", "two.test", "three.test"));
        await _store.AddAsync(ForDomains("beta", 100, "shared.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Equal("beta", (await selector.SelectForAsync("website@shared.test")).Provider?.Name);
        Assert.Equal("alpha", (await selector.SelectForAsync("website@two.test")).Provider?.Name);
    }

    [Fact]
    public async Task Once_the_least_shared_provider_is_used_up_the_next_least_shared_one_sends()
    {
        await _store.AddAsync(ForDomains("alpha", 100, "shared.test", "two.test", "three.test"));
        await _store.AddAsync(ForDomains("beta", 1, "shared.test"));
        var usage = new InMemoryUsageStore();
        var selector = await DomainSelectorAsync(usage, new FakeTime(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero)));

        await selector.RecordSentAsync("beta");

        Assert.Equal("alpha", (await selector.SelectForAsync("website@shared.test")).Provider?.Name);
    }

    [Fact]
    public async Task Providers_with_the_same_number_of_sending_domains_keep_the_configured_order()
    {
        var roster = new ProviderRoster(_store, [_alpha, _beta, new FakeProviderAdapter("gamma")]);
        await _store.AddAsync(ForDomains("gamma", 100, "shared.test", "other.test"));
        await _store.AddAsync(ForDomains("alpha", 100, "shared.test", "else.test"));
        await _store.AddAsync(ForDomains("beta", 100, "shared.test", "x.test", "y.test"));
        await roster.RefreshAsync();
        var selector = new RosterProviderSelector(roster, new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Equal("gamma", (await selector.SelectForAsync("website@shared.test")).Provider?.Name);
    }

    [Fact]
    public async Task With_no_provider_for_the_domain_there_is_no_provider_and_no_reset_time()
    {
        await _store.AddAsync(ForDomains("alpha", 1, "alpha-site.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        var choice = await selector.SelectForAsync("no-reply@beta-site.test");

        Assert.Null(choice.Provider);
        Assert.Null(choice.NextAvailableAt);
    }

    [Fact]
    public async Task When_every_provider_for_the_domain_is_used_up_the_earliest_reset_among_them_is_returned()
    {
        var now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        await _store.AddAsync(ForDomains("alpha", 1, "alpha-site.test"));
        await _store.AddAsync(ForDomains("beta", 100, "beta-site.test"));
        var usage = new InMemoryUsageStore();
        var selector = await DomainSelectorAsync(usage, new FakeTime(now));
        await selector.RecordSentAsync("alpha");

        var choice = await selector.SelectForAsync("support@alpha-site.test");

        Assert.Null(choice.Provider);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero), choice.NextAvailableAt);
    }

    // ALR-005: a provider left out of rotation raises an alert naming it and the reason.
    [Fact]
    public async Task A_provider_left_out_of_rotation_raises_an_alert()
    {
        var alerts = new RecordingAlertSink();
        await _store.AddAsync(Settings("alpha"));
        await _store.AddAsync(Settings("gone"));
        _store.Unreadable.Add("alpha");

        await new ProviderRoster(_store, [_alpha, _beta], alerts).RefreshAsync();

        Assert.Equal(["left-out:alpha", "left-out:gone"], alerts.Alerts.Select(a => a.Subject).Order());
        Assert.Contains("decrypted", alerts.Alerts.Single(a => a.Subject == "left-out:alpha").Description);
        Assert.All(alerts.Alerts, a => Assert.Equal(Mailgate.Core.Alerts.AlertKind.ProviderLeftOut, a.Kind));
    }

    // ROT-017: the roster's selector counts every recipient.
    [Fact]
    public async Task The_roster_selector_counts_each_recipient_against_the_quota()
    {
        await _store.AddAsync(ForDomains("alpha", 10, "site.test"));
        await _store.AddAsync(ForDomains("beta", 100, "site.test"));
        var usage = new InMemoryUsageStore();
        var selector = await DomainSelectorAsync(usage, new FakeTime(DateTimeOffset.UnixEpoch));

        await selector.RecordSentAsync("alpha", 8);

        Assert.Equal("alpha", (await selector.SelectForAsync("a@site.test", 2)).Provider?.Name);
        Assert.Equal("beta", (await selector.SelectForAsync("a@site.test", 3)).Provider?.Name);
    }
}
