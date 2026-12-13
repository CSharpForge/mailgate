using Mailgate.Core.Alerts;

namespace Mailgate.Core.Tests.Alerts;

/// <summary>ALR-001, ALR-006, ALR-007, ALR-009, ALR-012: the hub posts queued alerts to every enabled channel.</summary>
public class AlertHubTests
{
    private readonly InMemoryAlertChannelStore _store = new();
    private readonly FakeAlertChannelType _type = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));

    private AlertHub Hub() => new(_store, [_type], _time);

    private static Alert Failed(string site = "site-a") => new(AlertKind.MessageFailed, "failed:" + site, "Mail failed", "Details.");

    private Task<int?> Add(string name, string target, bool enabled = true) =>
        _store.AddAsync(new AlertChannelSettings("discord", name, enabled, target));

    [Fact]
    public async Task With_no_channel_nothing_is_posted_and_alerts_are_off()
    {
        var hub = Hub();
        await hub.RefreshAsync();

        hub.Raise(Failed());
        await hub.DrainAsync();

        Assert.False(hub.Enabled);
        Assert.Empty(_type.Posts);
    }

    [Fact]
    public async Task Every_enabled_channel_gets_each_alert_and_a_disabled_one_none()
    {
        await Add("Ops", "https://one.test/a");
        await Add("Team", "https://two.test/b");
        await Add("Muted", "https://three.test/c", enabled: false);
        var hub = Hub();
        await hub.RefreshAsync();

        hub.Raise(Failed());
        await hub.DrainAsync();

        Assert.True(hub.Enabled);
        Assert.Equal(["https://one.test/a", "https://two.test/b"], _type.Posts.Select(p => p.Target));
    }

    [Fact]
    public async Task A_change_applies_after_refresh_without_a_new_hub()
    {
        var hub = Hub();
        await hub.RefreshAsync();
        await Add("Ops", "https://one.test/a");

        hub.Raise(Failed("a"));
        await hub.DrainAsync();
        await hub.RefreshAsync();
        hub.Raise(Failed("b"));
        await hub.DrainAsync();

        Assert.Single(_type.Posts);
    }

    [Fact]
    public async Task Repeats_are_throttled_once_for_all_channels_and_counted_on_the_next_post()
    {
        await Add("Ops", "https://one.test/a");
        await Add("Team", "https://two.test/b");
        var hub = Hub();
        await hub.RefreshAsync();

        hub.Raise(Failed());
        hub.Raise(Failed());
        await hub.DrainAsync();
        _time.Set(_time.GetUtcNow().AddHours(1));
        hub.Raise(Failed());
        await hub.DrainAsync();

        Assert.Equal(4, _type.Posts.Count);
        Assert.All(_type.Posts.Skip(2), p => Assert.Contains("1 more like this", p.Note));
    }

    [Fact]
    public async Task A_full_queue_drops_alerts_and_says_so_on_the_next_post()
    {
        await Add("Ops", "https://one.test/a");
        var hub = Hub();
        await hub.RefreshAsync();

        for (var i = 0; i < AlertHub.Capacity + 2; i++)
        {
            hub.Raise(Failed("site-" + i));
        }

        Assert.Equal(2, hub.Dropped);
        await hub.DrainAsync();
        Assert.Contains("2 alerts were dropped", _type.Posts[0].Note);
    }

    [Fact]
    public async Task A_gone_channel_stops_until_it_is_refreshed_and_is_named_as_a_problem()
    {
        var id = (await Add("Ops", "https://gone.test/a"))!.Value;
        var hub = Hub();
        await hub.RefreshAsync();

        hub.Raise(Failed("a"));
        await hub.DrainAsync();
        hub.Raise(Failed("b"));
        await hub.DrainAsync();

        Assert.Single(_type.Posts);
        Assert.Contains("no longer exists", hub.Problems[id]);
        Assert.False(hub.Enabled);

        await hub.RefreshAsync();
        Assert.False(hub.Problems.ContainsKey(id));
    }

    [Fact]
    public async Task An_unreadable_channel_is_skipped_and_named_as_a_problem()
    {
        var id = (await Add("Ops", "https://one.test/a"))!.Value;
        _store.Unreadable.Add(id);
        var hub = Hub();
        await hub.RefreshAsync();

        hub.Raise(Failed());
        await hub.DrainAsync();

        Assert.Empty(_type.Posts);
        Assert.Contains("decrypted", hub.Problems[id]);
    }

    [Fact]
    public async Task A_test_goes_to_that_channel_only_even_when_it_is_off_and_is_never_throttled()
    {
        await Add("Ops", "https://one.test/a");
        var mutedId = (await Add("Muted", "https://two.test/b", enabled: false))!.Value;
        var hub = Hub();
        await hub.RefreshAsync();
        var muted = (await _store.ListAsync()).Single(c => c.Id == mutedId);

        Assert.Equal(AlertPostOutcome.Posted, await hub.TestAsync(muted));
        Assert.Equal(AlertPostOutcome.Posted, await hub.TestAsync(muted));

        Assert.Equal(["https://two.test/b", "https://two.test/b"], _type.Posts.Select(p => p.Target));
        Assert.All(_type.Posts, p => Assert.Equal(AlertKind.Test, p.Alert.Kind));
    }
}
