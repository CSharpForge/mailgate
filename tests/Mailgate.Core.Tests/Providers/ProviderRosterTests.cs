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

        Assert.Null(snapshot.SenderAddress);
        Assert.Empty(snapshot.Rotation);
        Assert.Empty(snapshot.Senders);
    }

    [Fact]
    public async Task Builds_each_stored_provider_in_order_with_the_from_address()
    {
        await _store.SetSenderAddressAsync("no-reply@example.test");
        await _store.AddAsync(Settings("beta", limit: 7));
        await _store.AddAsync(Settings("alpha"));

        var snapshot = await Roster().RefreshAsync();

        Assert.Equal(["beta", "alpha"], snapshot.Rotation.Select(p => p.Name));
        Assert.Equal(7, snapshot.Rotation[0].Quota.Limit);
        Assert.Same(_alpha.Sender, snapshot.Senders["alpha"]);
        Assert.Equal("no-reply@example.test", _alpha.Built.Single().SenderAddress);
        Assert.Equal("k-alpha", _alpha.Built.Single().Values["ApiKey"]);
    }

    [Fact]
    public async Task A_webhook_receiver_exists_only_for_a_provider_with_webhooks_and_a_secret()
    {
        await _store.SetSenderAddressAsync("no-reply@example.test");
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
        await _store.SetSenderAddressAsync("no-reply@example.test");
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
        await _store.SetSenderAddressAsync("no-reply@example.test");
        await _store.AddAsync(Settings("gone"));
        await _store.AddAsync(new ProviderSettings("alpha", new QuotaPolicy(1, QuotaWindow.Daily),
            new Dictionary<string, string> { ["ApiKey"] = FakeProviderAdapter.Refused, ["Region"] = "US" }, null));

        var snapshot = await Roster().RefreshAsync();

        Assert.Empty(snapshot.Rotation);
        Assert.Equal(["alpha", "gone"], snapshot.Problems.Keys.Order());
        Assert.DoesNotContain(FakeProviderAdapter.Refused, string.Join(" ", snapshot.Problems.Values));
    }

    [Fact]
    public async Task Without_a_from_address_no_provider_is_used()
    {
        await _store.AddAsync(Settings("alpha"));

        var snapshot = await Roster().RefreshAsync();

        Assert.Empty(snapshot.Rotation);
        Assert.True(snapshot.Problems.ContainsKey("alpha"));
    }

    [Fact]
    public async Task The_selector_follows_the_roster_and_ignores_reports_for_a_removed_provider()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
        var usage = new InMemoryUsageStore();
        var roster = Roster();
        var selector = new RosterProviderSelector(roster, usage, time);

        Assert.Null((await selector.SelectAsync()).Provider);

        await _store.SetSenderAddressAsync("no-reply@example.test");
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
        await _store.SetSenderAddressAsync("no-reply@shared.test");
        await _store.AddAsync(ForDomains("alpha", 100, "alpha-site.test"));
        await _store.AddAsync(ForDomains("beta", 100, "beta-site.test", "other.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Equal("alpha", (await selector.SelectForAsync("support@Alpha-Site.TEST")).Provider?.Name);
        Assert.Equal("beta", (await selector.SelectForAsync("no-reply@beta-site.test")).Provider?.Name);
        Assert.Null((await selector.SelectForAsync("no-reply@mail.alpha-site.test")).Provider);
    }

    [Fact]
    public async Task A_message_without_its_own_from_address_is_matched_on_the_shared_one()
    {
        await _store.SetSenderAddressAsync("no-reply@beta-site.test");
        await _store.AddAsync(ForDomains("alpha", 100, "alpha-site.test"));
        await _store.AddAsync(ForDomains("beta", 100, "beta-site.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Equal("beta", (await selector.SelectForAsync(null)).Provider?.Name);
    }

    [Fact]
    public async Task A_provider_without_sending_domains_may_send_for_any_domain_in_rotation_order()
    {
        await _store.SetSenderAddressAsync("no-reply@shared.test");
        await _store.AddAsync(Settings("alpha"));
        await _store.AddAsync(ForDomains("beta", 100, "beta-site.test"));
        var selector = await DomainSelectorAsync(new InMemoryUsageStore(), new FakeTime(DateTimeOffset.UnixEpoch));

        Assert.Equal("alpha", (await selector.SelectForAsync("no-reply@beta-site.test")).Provider?.Name);
        Assert.Equal("alpha", (await selector.SelectForAsync("someone@anywhere.test")).Provider?.Name);
    }

    [Fact]
    public async Task With_no_provider_for_the_domain_there_is_no_provider_and_no_reset_time()
    {
        await _store.SetSenderAddressAsync("no-reply@shared.test");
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
        await _store.SetSenderAddressAsync("no-reply@shared.test");
        await _store.AddAsync(ForDomains("alpha", 1, "alpha-site.test"));
        await _store.AddAsync(ForDomains("beta", 100, "beta-site.test"));
        var usage = new InMemoryUsageStore();
        var selector = await DomainSelectorAsync(usage, new FakeTime(now));
        await selector.RecordSentAsync("alpha");

        var choice = await selector.SelectForAsync("support@alpha-site.test");

        Assert.Null(choice.Provider);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero), choice.NextAvailableAt);
    }
}
