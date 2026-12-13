using Mailgate.Core.Alerts;

namespace Mailgate.Core.Tests.Alerts;

/// <summary>ALR-001, ALR-010 to ALR-013: the rules behind the Alerts page.</summary>
public class AlertAdminTests
{
    private const string Caller = "10.0.0.5";
    private const string Url = "https://discord.test/api/webhooks/1/secret-token";

    private readonly InMemoryAlertChannelStore _store = new();
    private readonly FakeAlertChannelType _type = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly AlertHub _hub;
    private readonly AlertAdmin _admin;

    public AlertAdminTests()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        _hub = new AlertHub(_store, [_type], time);
        _admin = new AlertAdmin(_store, _hub, _audit, time);
    }

    private static AlertChannelForm Form(string? name = "Ops", string? target = Url, bool enabled = true, string type = "discord") => new(type, name, target, enabled);

    [Fact]
    public async Task Adding_stores_the_channel_applies_it_at_once_and_audits_the_name_only()
    {
        var change = await _admin.AddAsync(Form(name: "  Ops  "), Caller);

        Assert.True(change.Succeeded);
        var channel = Assert.Single(await _store.ListAsync());
        Assert.Equal(("discord", "Ops", true, Url), (channel.Type, channel.Name, channel.Enabled, channel.Target));
        Assert.True(_hub.Enabled);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("alerts.channel.added", "Ops", Caller), (entry.Action, entry.Target, entry.Address));
        Assert.DoesNotContain("secret-token", entry.Target);
    }

    [Theory]
    [InlineData("nope", "Ops", Url, "Type")]
    [InlineData("discord", "", Url, "Name")]
    [InlineData("discord", "Bad\nname", Url, "Name")]
    [InlineData("discord", "Ops", "", "Target")]
    [InlineData("discord", "Ops", "ftp://not-allowed", "Target")]
    public async Task A_form_with_a_problem_names_the_field_and_changes_nothing(string type, string name, string target, string field)
    {
        var change = await _admin.AddAsync(Form(name: name, target: target, type: type), Caller);

        Assert.True(change.Errors.ContainsKey(field));
        Assert.Empty(await _store.ListAsync());
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task A_name_in_use_in_any_letter_case_is_refused()
    {
        await _admin.AddAsync(Form(name: "Ops"), Caller);

        var change = await _admin.AddAsync(Form(name: "OPS"), Caller);

        Assert.True(change.Errors.ContainsKey("Name"));
        Assert.Single(await _store.ListAsync());
    }

    [Fact]
    public async Task Editing_with_an_empty_target_keeps_it_and_can_switch_the_channel_off()
    {
        await _admin.AddAsync(Form(), Caller);
        var id = (await _store.ListAsync()).Single().Id;

        var change = await _admin.UpdateAsync(id, Form(name: "Ops 2", target: "", enabled: false), Caller);

        Assert.True(change.Succeeded);
        var channel = (await _store.ListAsync()).Single();
        Assert.Equal(("Ops 2", false, Url), (channel.Name, channel.Enabled, channel.Target));
        Assert.False(_hub.Enabled);
        Assert.Equal("alerts.channel.updated", _audit.Entries.Last().Action);
    }

    [Fact]
    public async Task An_unreadable_target_must_be_entered_again()
    {
        await _admin.AddAsync(Form(), Caller);
        var id = (await _store.ListAsync()).Single().Id;
        _store.Unreadable.Add(id);

        var refused = await _admin.UpdateAsync(id, Form(target: ""), Caller);
        var fixedUp = await _admin.UpdateAsync(id, Form(target: "https://discord.test/new"), Caller);

        Assert.True(refused.Errors.ContainsKey("Target"));
        Assert.True(fixedUp.Succeeded);
    }

    [Fact]
    public async Task Removing_needs_the_box_ticked()
    {
        await _admin.AddAsync(Form(), Caller);
        var id = (await _store.ListAsync()).Single().Id;

        var refused = await _admin.RemoveAsync(id, confirmed: false, Caller);
        var removed = await _admin.RemoveAsync(id, confirmed: true, Caller);

        Assert.True(refused.Errors.ContainsKey("Confirm"));
        Assert.True(removed.Succeeded);
        Assert.Empty(await _store.ListAsync());
        Assert.Equal("alerts.channel.removed", _audit.Entries.Last().Action);
        Assert.True((await _admin.RemoveAsync(id, true, Caller)).NotFound);
    }

    [Fact]
    public async Task A_test_says_whether_the_channel_took_it_and_is_audited()
    {
        await _admin.AddAsync(Form(name: "Good"), Caller);
        await _admin.AddAsync(Form(name: "Gone", target: "https://discord.test/gone"), Caller);
        var channels = await _store.ListAsync();

        var good = await _admin.TestAsync(channels.Single(c => c.Name == "Good").Id, Caller);
        var gone = await _admin.TestAsync(channels.Single(c => c.Name == "Gone").Id, Caller);

        Assert.True(good.Succeeded);
        Assert.Contains("posted", good.Note);
        Assert.Contains("no longer exists", gone.Errors["Target"]);
        Assert.Equal(["alerts.tested Good", "alerts.tested Gone"], _audit.Entries.Where(e => e.Action == "alerts.tested").Select(e => e.Action + " " + e.Target));
        Assert.True((await _admin.TestAsync(999, Caller)).NotFound);
    }
}
