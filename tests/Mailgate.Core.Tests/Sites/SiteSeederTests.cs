using Mailgate.Core.Sites;
using Mailgate.TestSupport;

namespace Mailgate.Core.Tests.Sites;

public class SiteSeederTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static SiteRecord Record(string id, string key, int rate = 60, IReadOnlyList<string>? networks = null) =>
        new(id, id.ToUpperInvariant(), null, ApiKeyAuthenticator.Hash(key), rate, networks ?? [], true, Now, Now);

    [Fact]
    public async Task Imports_the_configured_sites_into_an_empty_store_keeping_their_key_hashes()
    {
        var store = new InMemorySiteStore();

        var result = await SiteSeeder.SeedAsync(store, [Record("site-a", "key-a"), Record("site-b", "key-b")]);

        Assert.Equal(SiteSeedOutcome.Imported, result.Outcome);
        Assert.Equal(2, result.Imported);
        var stored = await store.ListAsync();
        Assert.Equal(
            new[] { ApiKeyAuthenticator.Hash("key-a"), ApiKeyAuthenticator.Hash("key-b") }.Order(),
            stored.Select(s => s.ApiKeySha256).Order());
    }

    [Fact]
    public async Task Ignores_the_configured_sites_when_the_store_already_has_sites()
    {
        var store = new InMemorySiteStore();
        store.Put(Record("existing", "key-existing"));

        var result = await SiteSeeder.SeedAsync(store, [Record("site-a", "key-a")]);

        Assert.Equal(SiteSeedOutcome.IgnoredStoreHasSites, result.Outcome);
        Assert.Equal(0, result.Imported);
        Assert.Equal(["existing"], (await store.ListAsync()).Select(s => s.Id).ToList());
    }

    [Fact]
    public async Task Does_nothing_when_no_sites_are_configured()
    {
        var store = new InMemorySiteStore();

        var result = await SiteSeeder.SeedAsync(store, []);

        Assert.Equal(SiteSeedOutcome.NothingConfigured, result.Outcome);
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task A_configured_site_that_breaks_a_rule_imports_nothing_and_names_the_problem()
    {
        var store = new InMemorySiteStore();

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            SiteSeeder.SeedAsync(store, [Record("site-a", "key-a"), Record("site-bound", "key-b", networks: ["10.0.0.0/33"])]));

        Assert.Contains("site-bound", error.Message);
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task Two_configured_sites_with_the_same_key_import_nothing()
    {
        var store = new InMemorySiteStore();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            SiteSeeder.SeedAsync(store, [Record("site-a", "same-key"), Record("site-b", "same-key")]));

        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task A_configured_site_that_breaks_a_rule_is_not_checked_when_the_configuration_is_ignored()
    {
        var store = new InMemorySiteStore();
        store.Put(Record("existing", "key-existing"));

        var result = await SiteSeeder.SeedAsync(store, [Record("site-bad", "key-b", rate: 0)]);

        Assert.Equal(SiteSeedOutcome.IgnoredStoreHasSites, result.Outcome);
    }
}
