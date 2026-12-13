using System.Net;
using System.Net.Http.Json;
using Mailgate.Core.Sites;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgate.Api.Tests;

/// <summary>Sites live in the store; the configuration only seeds an empty one (ADM-015 to ADM-018).</summary>
public class StoredSitesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private const string KeyNew = "test-key-for-a-new-site-0123456789abcdef";

    private static SiteRecord Record(string id, string key, bool enabled = true, IReadOnlyList<string>? networks = null) =>
        new(id, "Name of " + id, null, ApiKeyAuthenticator.Hash(key), 100, networks ?? [], enabled, Now, Now, "no-reply@" + id + ".test");

    private static async Task<HttpStatusCode> PostAsync(HttpClient client, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hi", textBody = "Hi" }),
        };
        request.Headers.Add("X-Api-Key", key);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task The_configured_sites_are_stored_on_the_first_start_with_their_key_hashes()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();

        var stored = await factory.SiteStore.ListAsync();

        Assert.Equal(["site-a", "site-b", "site-limited"], stored.Select(s => s.Id).Order().ToList());
        Assert.Equal(ApiKeyAuthenticator.Hash(MailgateFactory.KeyA), stored.Single(s => s.Id == "site-a").ApiKeySha256);
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, MailgateFactory.KeyA));
        Assert.Contains(factory.Logs.Lines, l => l.Contains("Imported 3 sites"));
    }

    [Fact]
    public async Task When_the_store_already_has_sites_the_configured_sites_are_ignored_with_a_warning_naming_the_setting()
    {
        using var factory = new MailgateFactory();
        factory.SiteStore.Put(Record("stored", KeyNew));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, KeyNew));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(client, MailgateFactory.KeyA));
        Assert.Equal(["stored"], (await factory.SiteStore.ListAsync()).Select(s => s.Id).ToList());
        Assert.Contains(factory.Logs.Lines, l => l.Contains("Mailgate:Sites") && l.Contains("ignored"));
    }

    [Fact]
    public async Task No_warning_is_logged_when_no_sites_are_configured()
    {
        using var factory = new MailgateFactory { ConfigureSites = false };
        factory.SiteStore.Put(Record("stored", KeyNew));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, KeyNew));
        Assert.DoesNotContain(factory.Logs.Lines, l => l.Contains("Mailgate:Sites"));
    }

    [Fact]
    public async Task A_site_added_to_the_store_works_after_a_refresh_without_a_restart()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(client, KeyNew));

        factory.SiteStore.Put(Record("added-later", KeyNew));
        await factory.Services.GetRequiredService<SiteDirectory>().RefreshAsync();

        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, KeyNew));
    }

    [Fact]
    public async Task A_disabled_site_gets_401_like_an_unknown_key_and_other_sites_keep_working()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, MailgateFactory.KeyA));

        factory.SiteStore.Disable("site-a");
        await factory.Services.GetRequiredService<SiteDirectory>().RefreshAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(client, MailgateFactory.KeyA));
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, MailgateFactory.KeyB));
    }

    [Fact]
    public async Task A_stored_site_with_an_invalid_network_stops_the_start_naming_the_site_and_the_entry()
    {
        using var factory = new MailgateFactory { ConfigureSites = false };
        factory.SiteStore.Put(Record("site-bound", KeyNew, networks: ["10.0.0.0/33"]));

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var text = error.ToString();
        Assert.Contains("site-bound", text);
        Assert.Contains("AllowedNetworks", text);
        Assert.Contains("10.0.0.0/33", text);
    }

    [Fact]
    public async Task A_configured_site_that_breaks_a_rule_stops_the_start_on_the_first_run()
    {
        using var factory = new MailgateFactory { SiteAHash = "not-a-hash" };

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("site-a", error.ToString());
        Assert.Empty(await factory.SiteStore.ListAsync());
    }
}
