using Mailgate.Core.Sites;
using Mailgate.Infrastructure.Sites;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Tests.Sites;

[Collection(SqlServerCollection.Name)]
public class SqlSiteStoreTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static SiteRecord Record(string id, string key, string? replyTo = null, IReadOnlyList<string>? networks = null, bool enabled = true, int rate = 60) =>
        new(id, "Name of " + id, replyTo, ApiKeyAuthenticator.Hash(key), rate, networks ?? [], enabled, Now, Now.AddMinutes(5));

    private async Task<(TestDatabase Db, SqlSiteStore Store)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlSiteStore(db));
    }

    [Fact]
    public async Task A_new_database_has_no_sites()
    {
        var (_, store) = await CreateAsync();

        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task Imported_sites_come_back_with_every_field_even_after_a_restart()
    {
        var (db, store) = await CreateAsync();
        var a = Record("site-a", "key-a", replyTo: "reply@example.test", networks: ["192.168.0.50", "10.0.0.0/8", "fd00::/8"], rate: 25);
        var b = Record("site-b", "key-b", enabled: false);

        var imported = await store.ImportIfEmptyAsync([a, b]);
        var restarted = await new SqlSiteStore(db).ListAsync();

        Assert.Equal(2, imported);
        Assert.Equal(2, restarted.Count);
        var storedA = restarted.Single(s => s.Id == "site-a");
        Assert.Equal(a.DisplayName, storedA.DisplayName);
        Assert.Equal("reply@example.test", storedA.ReplyTo);
        Assert.Equal(a.ApiKeySha256, storedA.ApiKeySha256);
        Assert.Equal(25, storedA.RatePerMinute);
        Assert.Equal(["192.168.0.50", "10.0.0.0/8", "fd00::/8"], storedA.AllowedNetworks);
        Assert.True(storedA.Enabled);
        Assert.Equal(a.CreatedAt, storedA.CreatedAt);
        Assert.Equal(a.KeyCreatedAt, storedA.KeyCreatedAt);
        var storedB = restarted.Single(s => s.Id == "site-b");
        Assert.Null(storedB.ReplyTo);
        Assert.Empty(storedB.AllowedNetworks);
        Assert.False(storedB.Enabled);
    }

    [Fact]
    public async Task Import_adds_nothing_when_the_store_already_has_a_site()
    {
        var (_, store) = await CreateAsync();
        await store.ImportIfEmptyAsync([Record("first", "key-first")]);

        var imported = await store.ImportIfEmptyAsync([Record("second", "key-second")]);

        Assert.Equal(0, imported);
        Assert.Equal(["first"], (await store.ListAsync()).Select(s => s.Id).ToList());
    }

    [Fact]
    public async Task Two_imports_at_the_same_moment_end_with_exactly_one_of_them_stored()
    {
        var (db, _) = await CreateAsync();
        var first = new SqlSiteStore(db);
        var second = new SqlSiteStore(db);

        var results = await Task.WhenAll(
            first.ImportIfEmptyAsync([Record("from-first", "key-1"), Record("from-first-too", "key-2")]),
            second.ImportIfEmptyAsync([Record("from-second", "key-3")]));

        Assert.Single(results, r => r > 0);
        var stored = (await first.ListAsync()).Select(s => s.Id).Order().ToList();
        Assert.True(
            stored.SequenceEqual(["from-first", "from-first-too"]) || stored.SequenceEqual(["from-second"]),
            "Both imports were partly stored: " + string.Join(", ", stored));
    }

    [Fact]
    public async Task The_database_refuses_two_sites_with_the_same_id_or_the_same_key_hash()
    {
        var (_, store) = await CreateAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => store.ImportIfEmptyAsync([Record("same", "key-1"), Record("same", "key-2")]));
        await Assert.ThrowsAnyAsync<Exception>(() => store.ImportIfEmptyAsync([Record("one", "same-key"), Record("two", "same-key")]));

        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task The_sql_in_the_deploy_guide_adds_rotates_and_disables_a_site_that_mailgate_then_reads()
    {
        var (db, store) = await CreateAsync();
        const string first = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string second = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        await using var ctx = db.CreateDbContext();

        // These statements are copied from deploy/README.md ("Change a site"), with real hashes in place of the placeholders.
        await ctx.Database.ExecuteSqlRawAsync(
            "INSERT INTO Sites (Id, DisplayName, ReplyTo, ApiKeySha256, RatePerMinute, AllowedNetworks, Enabled, CreatedAt, KeyCreatedAt) " +
            "VALUES ('my-site', 'My Site', 'owner@example.com', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 60, '192.168.0.50', 1, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET())");
        var added = Assert.Single(await store.ListAsync());
        Assert.Equal(("my-site", "My Site", "owner@example.com", first, 60, true), (added.Id, added.DisplayName, added.ReplyTo, added.ApiKeySha256, added.RatePerMinute, added.Enabled));
        Assert.Equal(["192.168.0.50"], added.AllowedNetworks);

        await ctx.Database.ExecuteSqlRawAsync(
            "UPDATE Sites SET ApiKeySha256 = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', KeyCreatedAt = SYSDATETIMEOFFSET() WHERE Id = 'my-site'");
        await ctx.Database.ExecuteSqlRawAsync("UPDATE Sites SET Enabled = 0 WHERE Id = 'my-site'");

        var changed = Assert.Single(await store.ListAsync());
        Assert.Equal(second, changed.ApiKeySha256);
        Assert.False(changed.Enabled);
        Assert.True(changed.KeyCreatedAt >= added.KeyCreatedAt);
    }

    [Fact]
    public async Task Adding_a_site_stores_it_with_every_field()
    {
        var (db, store) = await CreateAsync();
        var site = Record("site-a", "key-a", replyTo: "reply@example.test", networks: ["10.0.0.0/8", "192.168.0.5"], rate: 7);

        var result = await store.AddAsync(site);

        Assert.Equal(SiteAddResult.Added, result);
        var stored = Assert.Single(await new SqlSiteStore(db).ListAsync());
        Assert.Equal(site with { AllowedNetworks = stored.AllowedNetworks }, stored);
        Assert.Equal(["10.0.0.0/8", "192.168.0.5"], stored.AllowedNetworks);
    }

    [Theory]
    [InlineData("site-a")]
    [InlineData("SITE-A")]
    public async Task Adding_a_site_with_a_taken_id_in_any_letter_case_stores_nothing(string id)
    {
        var (_, store) = await CreateAsync();
        await store.AddAsync(Record("site-a", "key-a"));

        var result = await store.AddAsync(Record(id, "key-other"));

        Assert.Equal(SiteAddResult.IdTaken, result);
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Adding_a_site_with_a_taken_key_hash_stores_nothing()
    {
        var (_, store) = await CreateAsync();
        await store.AddAsync(Record("site-a", "key-a"));

        var result = await store.AddAsync(Record("site-b", "key-a") with { ApiKeySha256 = ApiKeyAuthenticator.Hash("key-a").ToUpperInvariant() });

        Assert.Equal(SiteAddResult.KeyTaken, result);
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Updating_changes_only_the_settings_not_the_id_the_key_the_state_or_the_times()
    {
        var (db, store) = await CreateAsync();
        var original = Record("site-a", "key-a", replyTo: "old@example.test", enabled: false);
        await store.AddAsync(original);

        var found = await store.UpdateAsync("SITE-A", "New name", null, 5, ["10.0.0.0/8"]);

        Assert.True(found);
        var stored = Assert.Single(await new SqlSiteStore(db).ListAsync());
        Assert.Equal(("site-a", "New name", null, 5), (stored.Id, stored.DisplayName, stored.ReplyTo, stored.RatePerMinute));
        Assert.Equal(["10.0.0.0/8"], stored.AllowedNetworks);
        Assert.Equal((original.ApiKeySha256, false, original.CreatedAt, original.KeyCreatedAt), (stored.ApiKeySha256, stored.Enabled, stored.CreatedAt, stored.KeyCreatedAt));
    }

    [Fact]
    public async Task Changing_the_key_hash_stores_it_in_lower_case_and_records_when()
    {
        var (db, store) = await CreateAsync();
        await store.AddAsync(Record("site-a", "key-a"));
        var later = Now.AddDays(3);

        var found = await store.SetKeyHashAsync("site-a", ApiKeyAuthenticator.Hash("key-new").ToUpperInvariant(), later);

        Assert.True(found);
        var stored = Assert.Single(await new SqlSiteStore(db).ListAsync());
        Assert.Equal(ApiKeyAuthenticator.Hash("key-new"), stored.ApiKeySha256);
        Assert.Equal((Now, later), (stored.CreatedAt, stored.KeyCreatedAt));
    }

    [Fact]
    public async Task Enabling_and_disabling_change_only_the_state()
    {
        var (db, store) = await CreateAsync();
        await store.AddAsync(Record("site-a", "key-a"));

        Assert.True(await store.SetEnabledAsync("site-a", false));
        Assert.False(Assert.Single(await new SqlSiteStore(db).ListAsync()).Enabled);

        Assert.True(await store.SetEnabledAsync("SITE-A", true));
        var stored = Assert.Single(await new SqlSiteStore(db).ListAsync());
        Assert.True(stored.Enabled);
        Assert.Equal("Name of site-a", stored.DisplayName);
    }

    [Fact]
    public async Task Changing_a_site_that_does_not_exist_says_so_and_changes_nothing()
    {
        var (_, store) = await CreateAsync();
        await store.AddAsync(Record("site-a", "key-a"));

        Assert.False(await store.UpdateAsync("nope", "x", null, 1, []));
        Assert.False(await store.SetKeyHashAsync("nope", ApiKeyAuthenticator.Hash("x"), Now));
        Assert.False(await store.SetEnabledAsync("nope", false));
        Assert.Equal(Record("site-a", "key-a").DisplayName, Assert.Single(await store.ListAsync()).DisplayName);
    }

    [Fact]
    public async Task The_key_hash_is_stored_in_lower_case()
    {
        var (_, store) = await CreateAsync();
        var upper = Record("site-a", "key-a") with { ApiKeySha256 = ApiKeyAuthenticator.Hash("key-a").ToUpperInvariant() };

        await store.ImportIfEmptyAsync([upper]);

        Assert.Equal(ApiKeyAuthenticator.Hash("key-a"), (await store.ListAsync()).Single().ApiKeySha256);
    }


    // SIT-010: a site's own From address is stored, changed and cleared.
    [Fact]
    public async Task A_sites_from_address_is_stored_changed_and_cleared()
    {
        var (db, store) = await CreateAsync();

        await store.AddAsync(Record("site-a", "key-a") with { FromAddress = "support@alpha-site.test" });
        Assert.Equal("support@alpha-site.test", Assert.Single(await new SqlSiteStore(db).ListAsync()).FromAddress);

        await store.UpdateAsync("site-a", "Name of site-a", null, 60, [], "no-reply@beta-site.test");
        Assert.Equal("no-reply@beta-site.test", Assert.Single(await new SqlSiteStore(db).ListAsync()).FromAddress);

        await store.UpdateAsync("site-a", "Name of site-a", null, 60, [], null);
        Assert.Null(Assert.Single(await new SqlSiteStore(db).ListAsync()).FromAddress);
    }

    [Fact]
    public async Task Imported_sites_keep_their_from_address()
    {
        var (db, store) = await CreateAsync();

        await store.ImportIfEmptyAsync([Record("site-a", "key-a") with { FromAddress = "support@alpha-site.test" }, Record("site-b", "key-b")]);

        var listed = await new SqlSiteStore(db).ListAsync();
        Assert.Equal("support@alpha-site.test", listed.Single(s => s.Id == "site-a").FromAddress);
        Assert.Null(listed.Single(s => s.Id == "site-b").FromAddress);
    }
}
