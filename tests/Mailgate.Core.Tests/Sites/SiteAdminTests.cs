using Mailgate.Core.Sites;
using Mailgate.TestSupport;

namespace Mailgate.Core.Tests.Sites;

public class SiteAdminTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private const string Address = "192.168.0.5";

    private sealed class Setup
    {
        public InMemorySiteStore Store { get; } = new();

        public InMemoryAuditLog Audit { get; } = new();

        public FakeTime Time { get; } = new(Start);

        public SiteDirectory Directory { get; }

        public SiteAdmin Admin { get; }

        public Setup()
        {
            Directory = new SiteDirectory(Store);
            Admin = new SiteAdmin(Store, Directory, Audit, Time);
            Directory.RefreshAsync().GetAwaiter().GetResult();
        }
    }

    private static SiteForm Form(string id = "my-site", string name = "My Site", string? replyTo = "owner@example.test", string rate = "60", string networks = "", string from = "support@my-site.test") =>
        new(id, name, replyTo, rate, networks, from);

    [Fact]
    public async Task Creating_a_site_stores_only_the_hash_and_the_new_key_works_at_once()
    {
        var s = new Setup();

        var created = await s.Admin.CreateAsync(Form(networks: "192.168.0.50"), Address);

        Assert.True(created.Succeeded);
        var key = Assert.IsType<string>(created.Key);
        var stored = Assert.Single(await s.Store.ListAsync());
        Assert.Equal(ApiKeyAuthenticator.Hash(key), stored.ApiKeySha256);
        Assert.Equal(("my-site", "My Site", "owner@example.test", 60, true), (stored.Id, stored.DisplayName, stored.ReplyTo, stored.RatePerMinute, stored.Enabled));
        Assert.Equal(["192.168.0.50"], stored.AllowedNetworks);
        Assert.Equal((Start, Start), (stored.CreatedAt, stored.KeyCreatedAt));
        Assert.DoesNotContain(key, stored.ToString());
        Assert.Equal("my-site", s.Directory.Authenticate(key)?.Id);
    }

    [Fact]
    public async Task Creating_a_site_is_audited_with_the_id_and_address_and_never_the_key_or_hash()
    {
        var s = new Setup();

        var created = await s.Admin.CreateAsync(Form(), Address);

        var entry = Assert.Single(s.Audit.Entries);
        Assert.Equal(("site.created", "my-site", Address, Start), (entry.Action, entry.Target, entry.Address, entry.At));
        Assert.DoesNotContain(created.Key!, entry.ToString());
        Assert.DoesNotContain(ApiKeyAuthenticator.Hash(created.Key!), entry.ToString());
    }

    [Fact]
    public async Task Two_sites_get_different_keys()
    {
        var s = new Setup();

        var a = await s.Admin.CreateAsync(Form("site-a"), Address);
        var b = await s.Admin.CreateAsync(Form("site-b"), Address);

        Assert.NotEqual(a.Key, b.Key);
        Assert.Equal("site-a", s.Directory.Authenticate(a.Key)?.Id);
        Assert.Equal("site-b", s.Directory.Authenticate(b.Key)?.Id);
    }

    [Fact]
    public async Task A_form_with_problems_is_refused_naming_each_field_and_stores_and_audits_nothing()
    {
        var s = new Setup();

        var created = await s.Admin.CreateAsync(Form(id: "bad id", name: "", rate: "0", networks: "nope"), Address);

        Assert.False(created.Succeeded);
        Assert.Null(created.Key);
        Assert.Equal(["AllowedNetworks", "DisplayName", "Id", "RatePerMinute"], created.Errors.Keys.Order().ToList());
        Assert.Empty(await s.Store.ListAsync());
        Assert.Empty(s.Audit.Entries);
    }

    [Theory]
    [InlineData("my-site")]
    [InlineData("MY-SITE")]
    public async Task A_taken_id_is_refused_even_when_that_site_is_disabled_and_the_old_site_is_untouched(string again)
    {
        var s = new Setup();
        var first = await s.Admin.CreateAsync(Form(), Address);
        await s.Admin.SetEnabledAsync("my-site", false, Address);
        s.Audit.Entries.ToList();

        var second = await s.Admin.CreateAsync(Form(again, name: "Someone else"), Address);

        Assert.False(second.Succeeded);
        Assert.Contains("Id", second.Errors.Keys);
        var stored = Assert.Single(await s.Store.ListAsync());
        Assert.Equal("My Site", stored.DisplayName);
        Assert.Equal(ApiKeyAuthenticator.Hash(first.Key!), stored.ApiKeySha256);
    }

    [Fact]
    public async Task Editing_changes_the_settings_for_the_next_request_and_keeps_the_key_the_id_and_the_enabled_state()
    {
        var s = new Setup();
        var created = await s.Admin.CreateAsync(Form(), Address);
        s.Time.Set(Start.AddHours(1));

        var edited = await s.Admin.UpdateAsync("my-site", Form(id: "ignored", name: "Renamed", replyTo: "", rate: "5", networks: "10.0.0.0/8"), Address);

        Assert.True(edited.Succeeded);
        Assert.Null(edited.Key);
        var site = s.Directory.Authenticate(created.Key);
        Assert.Equal(("my-site", "Renamed", null, 5), (site!.Id, site.DisplayName, site.ReplyTo, site.RatePerMinute));
        Assert.NotNull(site.AllowedNetworks);
        var stored = Assert.Single(await s.Store.ListAsync());
        Assert.Equal(ApiKeyAuthenticator.Hash(created.Key!), stored.ApiKeySha256);
        Assert.Equal(Start, stored.KeyCreatedAt);
        Assert.True(stored.Enabled);
        var entry = s.Audit.Entries.Last();
        Assert.Equal(("site.updated", "my-site"), (entry.Action, entry.Target));
    }

    [Fact]
    public async Task An_edit_with_a_problem_is_refused_naming_the_field_and_changes_nothing()
    {
        var s = new Setup();
        var created = await s.Admin.CreateAsync(Form(), Address);
        var before = (await s.Store.ListAsync()).Single();
        var auditBefore = s.Audit.Entries.Count;

        var edited = await s.Admin.UpdateAsync("my-site", Form(name: "Renamed", replyTo: "not an address", rate: "7"), Address);

        Assert.False(edited.Succeeded);
        Assert.Equal(["ReplyTo"], edited.Errors.Keys.ToList());
        Assert.Equal(before, (await s.Store.ListAsync()).Single());
        Assert.Equal("My Site", s.Directory.Authenticate(created.Key)!.DisplayName);
        Assert.Equal(auditBefore, s.Audit.Entries.Count);
    }

    [Fact]
    public async Task Editing_a_site_that_does_not_exist_says_so_and_audits_nothing()
    {
        var s = new Setup();

        var edited = await s.Admin.UpdateAsync("nope", Form(), Address);

        Assert.True(edited.NotFound);
        Assert.False(edited.Succeeded);
        Assert.Empty(s.Audit.Entries);
    }

    [Fact]
    public async Task Rotating_a_key_shows_a_new_one_and_stops_the_old_one_at_once()
    {
        var s = new Setup();
        var created = await s.Admin.CreateAsync(Form(), Address);
        s.Time.Set(Start.AddDays(1));

        var rotated = await s.Admin.RotateKeyAsync("my-site", Address);

        Assert.True(rotated.Succeeded);
        Assert.NotEqual(created.Key, rotated.Key);
        Assert.Null(s.Directory.Authenticate(created.Key));
        Assert.Equal("my-site", s.Directory.Authenticate(rotated.Key)?.Id);
        var stored = Assert.Single(await s.Store.ListAsync());
        Assert.Equal(ApiKeyAuthenticator.Hash(rotated.Key!), stored.ApiKeySha256);
        Assert.Equal(Start.AddDays(1), stored.KeyCreatedAt);
        Assert.Equal(Start, stored.CreatedAt);
        var entry = s.Audit.Entries.Last();
        Assert.Equal(("site.key_rotated", "my-site"), (entry.Action, entry.Target));
        Assert.DoesNotContain(rotated.Key!, entry.ToString());
        Assert.DoesNotContain(ApiKeyAuthenticator.Hash(rotated.Key!), entry.ToString());
    }

    [Fact]
    public async Task Rotating_the_key_of_an_unknown_site_says_so()
    {
        var s = new Setup();

        var rotated = await s.Admin.RotateKeyAsync("nope", Address);

        Assert.True(rotated.NotFound);
        Assert.Null(rotated.Key);
        Assert.Empty(s.Audit.Entries);
    }

    [Fact]
    public async Task Disabling_makes_the_key_unknown_keeps_the_site_and_enabling_brings_it_back()
    {
        var s = new Setup();
        var created = await s.Admin.CreateAsync(Form(), Address);
        var other = await s.Admin.CreateAsync(Form("other"), Address);

        var disabled = await s.Admin.SetEnabledAsync("my-site", false, Address);

        Assert.True(disabled.Succeeded);
        Assert.Null(s.Directory.Authenticate(created.Key));
        Assert.Equal("other", s.Directory.Authenticate(other.Key)?.Id);
        Assert.Contains(await s.Store.ListAsync(), x => x.Id == "my-site" && !x.Enabled);
        Assert.Equal("site.disabled", s.Audit.Entries.Last().Action);

        var enabled = await s.Admin.SetEnabledAsync("my-site", true, Address);

        Assert.True(enabled.Succeeded);
        Assert.Equal("my-site", s.Directory.Authenticate(created.Key)?.Id);
        Assert.Equal("site.enabled", s.Audit.Entries.Last().Action);
    }

    [Fact]
    public async Task Setting_the_state_a_site_already_has_succeeds_without_an_audit_entry()
    {
        var s = new Setup();
        await s.Admin.CreateAsync(Form(), Address);
        var count = s.Audit.Entries.Count;

        var again = await s.Admin.SetEnabledAsync("my-site", true, Address);

        Assert.True(again.Succeeded);
        Assert.Equal(count, s.Audit.Entries.Count);
    }

    [Fact]
    public async Task Disabling_an_unknown_site_says_so()
    {
        var s = new Setup();

        Assert.True((await s.Admin.SetEnabledAsync("nope", false, Address)).NotFound);
    }

    [Fact]
    public async Task A_disabled_site_can_still_have_its_settings_edited_and_its_key_rotated()
    {
        var s = new Setup();
        var created = await s.Admin.CreateAsync(Form(), Address);
        await s.Admin.SetEnabledAsync("my-site", false, Address);

        var edited = await s.Admin.UpdateAsync("my-site", Form(name: "Still disabled"), Address);
        var rotated = await s.Admin.RotateKeyAsync("my-site", Address);

        Assert.True(edited.Succeeded);
        Assert.True(rotated.Succeeded);
        Assert.Null(s.Directory.Authenticate(created.Key));
        Assert.Null(s.Directory.Authenticate(rotated.Key));
        Assert.False((await s.Store.ListAsync()).Single().Enabled);
    }


    // SIT-010, ADM-011, ADM-012: a site's own From address is stored, editable, and used for the next request.
    [Fact]
    public async Task A_site_can_be_created_with_its_own_from_address_and_it_applies_at_once()
    {
        var s = new Setup();

        var created = await s.Admin.CreateAsync(new SiteForm("my-site", "My Site", null, "60", "", "support@alpha-site.test"), Address);

        Assert.True(created.Succeeded);
        Assert.Equal("support@alpha-site.test", Assert.Single(await s.Store.ListAsync()).FromAddress);
        Assert.Equal("support@alpha-site.test", s.Directory.Authenticate(created.Key)?.FromAddress);
    }

    [Fact]
    public async Task Editing_a_site_changes_its_from_address_for_the_next_request_and_it_cannot_be_cleared()
    {
        var s = new Setup();
        var created = await s.Admin.CreateAsync(Form(), Address);

        await s.Admin.UpdateAsync("my-site", new SiteForm(null, "My Site", null, "60", "", "no-reply@beta-site.test"), Address);
        Assert.Equal("no-reply@beta-site.test", Assert.Single(await s.Store.ListAsync()).FromAddress);
        Assert.Equal("no-reply@beta-site.test", s.Directory.Authenticate(created.Key)?.FromAddress);

        var cleared = await s.Admin.UpdateAsync("my-site", new SiteForm(null, "My Site", null, "60", "", " "), Address);
        Assert.Contains("FromAddress", cleared.Errors.Keys);
        Assert.Equal("no-reply@beta-site.test", Assert.Single(await s.Store.ListAsync()).FromAddress);
    }

    [Fact]
    public async Task A_bad_from_address_is_refused_and_changes_nothing()
    {
        var s = new Setup();
        await s.Admin.CreateAsync(Form(), Address);
        var auditBefore = s.Audit.Entries.Count;

        var change = await s.Admin.UpdateAsync("my-site", new SiteForm(null, "Renamed", null, "60", "", "not-an-address"), Address);

        Assert.False(change.Succeeded);
        Assert.Contains("FromAddress", change.Errors.Keys);
        Assert.Equal("My Site", Assert.Single(await s.Store.ListAsync()).DisplayName);
        Assert.Equal(auditBefore, s.Audit.Entries.Count);
    }
}
