using Mailgate.Core.Sites;
using Mailgate.TestSupport;

namespace Mailgate.Core.Tests.Sites;

public class SiteDirectoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private const string KeyA = "key-for-site-a-0123456789abcdef";
    private const string KeyB = "key-for-site-b-0123456789abcdef";

    private static SiteRecord Record(string id, string key, bool enabled = true, int rate = 60, IReadOnlyList<string>? networks = null) =>
        new(id, id.ToUpperInvariant(), null, ApiKeyAuthenticator.Hash(key), rate, networks ?? [], enabled, Now, Now);

    [Fact]
    public async Task Finds_the_site_for_a_key_after_loading_the_stored_sites()
    {
        var store = new InMemorySiteStore();
        store.Put(Record("site-a", KeyA));
        store.Put(Record("site-b", KeyB));
        var directory = new SiteDirectory(store);

        await directory.RefreshAsync();

        Assert.Equal("site-a", directory.Authenticate(KeyA)?.Id);
        Assert.Equal("site-b", directory.Authenticate(KeyB)?.Id);
        Assert.Null(directory.Authenticate("unknown"));
    }

    [Fact]
    public async Task A_change_in_the_store_takes_effect_on_the_next_refresh_without_a_restart()
    {
        var store = new InMemorySiteStore();
        store.Put(Record("site-a", KeyA));
        var directory = new SiteDirectory(store);
        await directory.RefreshAsync();
        Assert.Null(directory.Authenticate(KeyB));

        store.Put(Record("site-b", KeyB));
        store.Put(Record("site-a", KeyA, rate: 5));
        await directory.RefreshAsync();

        Assert.Equal("site-b", directory.Authenticate(KeyB)?.Id);
        Assert.Equal(5, directory.Authenticate(KeyA)?.RatePerMinute);
    }

    [Fact]
    public async Task A_disabled_sites_key_behaves_like_an_unknown_key()
    {
        var store = new InMemorySiteStore();
        store.Put(Record("site-a", KeyA));
        store.Put(Record("site-b", KeyB, enabled: false));
        var directory = new SiteDirectory(store);

        await directory.RefreshAsync();

        Assert.Equal("site-a", directory.Authenticate(KeyA)?.Id);
        Assert.Null(directory.Authenticate(KeyB));
    }

    [Fact]
    public async Task A_stored_site_with_an_invalid_network_stops_the_load_naming_the_site()
    {
        var store = new InMemorySiteStore();
        store.Put(Record("site-bound", KeyA, networks: ["not-an-address"]));
        var directory = new SiteDirectory(store);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => directory.RefreshAsync());

        Assert.Contains("site-bound", error.Message);
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_sites_that_were_loaded_before()
    {
        var store = new InMemorySiteStore();
        store.Put(Record("site-a", KeyA));
        var directory = new SiteDirectory(store);
        await directory.RefreshAsync();

        store.Put(Record("site-bad", KeyB, rate: 0));
        await Assert.ThrowsAsync<ArgumentException>(() => directory.RefreshAsync());

        Assert.Equal("site-a", directory.Authenticate(KeyA)?.Id);
    }

    [Fact]
    public void Asking_before_anything_was_loaded_is_a_programming_error()
    {
        var directory = new SiteDirectory(new InMemorySiteStore());

        Assert.Throws<InvalidOperationException>(() => directory.Authenticate(KeyA));
    }
}
