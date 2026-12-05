using System.Net;
using System.Net.Http.Json;
using Mailgate.Core.Queue;

namespace Mailgate.Api.Tests;

public class AccessControlTests
{
    private const string Outsider = "203.0.113.5";
    private const string Insider = "192.168.1.10";
    private static readonly string AnyMessage = $"/v1/emails/{Guid.NewGuid()}";

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string? from = null,
        string? apiKey = MailgateFactory.KeyA,
        params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path);
        if (from is not null)
        {
            request.Headers.Add(SimulatedCallerStartupFilter.Header, from);
        }

        if (apiKey is not null)
        {
            request.Headers.Add("X-Api-Key", apiKey);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request);
    }

    private static MailgateFactory Factory(string[]? allowed = null, string[]? proxies = null, bool openApi = false)
    {
        var factory = new MailgateFactory();
        for (var i = 0; allowed is not null && i < allowed.Length; i++)
        {
            factory.ExtraSettings[$"Mailgate:Access:AllowedNetworks:{i}"] = allowed[i];
        }

        for (var i = 0; proxies is not null && i < proxies.Length; i++)
        {
            factory.ExtraSettings[$"Mailgate:Access:TrustedProxies:{i}"] = proxies[i];
        }

        if (openApi)
        {
            factory.ExtraSettings["Mailgate:OpenApi:Enabled"] = "true";
        }

        return factory;
    }

    [Theory]
    [InlineData("192.168.1.10")]
    [InlineData("10.0.0.7")]
    [InlineData("172.20.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:192.168.1.10")]
    public async Task Local_and_private_callers_reach_the_api_by_default(string caller)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Get, AnyMessage, caller);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); // reached the API: no such message
    }

    [Fact]
    public async Task A_caller_with_no_network_address_counts_as_local()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, AnyMessage)).StatusCode);
    }

    [Theory]
    [InlineData("203.0.113.5")]
    [InlineData("8.8.8.8")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:203.0.113.5")]
    public async Task Public_callers_get_403_with_an_empty_body_even_with_a_valid_key(string caller)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Get, AnyMessage, caller);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_network_check_comes_before_the_api_key_and_covers_every_path()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Post, "/v1/emails", Outsider, apiKey: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, "/", Outsider, apiKey: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, "/admin", Outsider, apiKey: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, AnyMessage, Insider, apiKey: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, "/admin", Insider, apiKey: null)).StatusCode);
    }

    [Fact]
    public async Task Webhooks_are_the_one_public_door_and_are_checked_by_their_own_secret()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var ok = await SendAsync(client, HttpMethod.Post, "/webhooks/test", Outsider, apiKey: null, ("X-Test-Secret", "ok"));
        var wrong = await SendAsync(client, HttpMethod.Post, "/webhooks/test", Outsider, apiKey: null, ("X-Test-Secret", "wrong"));

        Assert.NotEqual(HttpStatusCode.Forbidden, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task Webhooks_behind_a_proxy_that_is_not_configured_still_work_because_the_secret_protects_them()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Post, "/webhooks/test", "172.18.0.2", apiKey: null, ("X-Test-Secret", "ok"), ("X-Forwarded-For", "198.51.100.9"));

        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Configured_networks_replace_the_defaults()
    {
        using var factory = Factory(allowed: ["203.0.113.0/24"]);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, AnyMessage, "203.0.113.77")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, AnyMessage, Insider)).StatusCode);
    }

    [Theory]
    [InlineData("X-Forwarded-For", "192.168.1.50")]
    [InlineData("X-Forwarded-For", "203.0.113.9")]
    [InlineData("X-Forwarded-Proto", "https")]
    [InlineData("X-Forwarded-Host", "mail.example.test")]
    [InlineData("Forwarded", "for=192.168.1.50")]
    [InlineData("X-Real-IP", "192.168.1.50")]
    public async Task A_forwarding_header_from_anyone_but_a_trusted_proxy_is_refused_even_from_a_private_address(string header, string value)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Get, AnyMessage, Insider, MailgateFactory.KeyA, (header, value));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_trusted_proxy_makes_the_forwarded_address_the_callers_address()
    {
        using var factory = Factory(proxies: ["172.18.0.2"]);
        using var client = factory.CreateClient();

        var fromInternet = await SendAsync(client, HttpMethod.Get, AnyMessage, "172.18.0.2", MailgateFactory.KeyA, ("X-Forwarded-For", Outsider));
        var fromLan = await SendAsync(client, HttpMethod.Get, AnyMessage, "172.18.0.2", MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"));
        var proxyItself = await SendAsync(client, HttpMethod.Get, AnyMessage, "172.18.0.2");

        Assert.Equal(HttpStatusCode.Forbidden, fromInternet.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, fromLan.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, proxyItself.StatusCode);
    }

    [Fact]
    public async Task A_proxy_range_can_be_trusted_and_other_senders_of_forwarding_headers_are_still_refused()
    {
        using var factory = Factory(proxies: ["172.18.0.0/16"]);
        using var client = factory.CreateClient();

        var viaProxy = await SendAsync(client, HttpMethod.Get, AnyMessage, "172.18.5.9", MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"));
        var notTheProxy = await SendAsync(client, HttpMethod.Get, AnyMessage, "10.0.0.5", MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"));

        Assert.Equal(HttpStatusCode.NotFound, viaProxy.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, notTheProxy.StatusCode);
    }

    [Theory]
    [InlineData("203.0.113.9, 192.168.1.50")]
    [InlineData("192.168.1.50, 192.168.1.60")]
    public async Task A_longer_forwarding_chain_is_refused_even_when_the_last_entry_is_a_local_address(string chain)
    {
        using var factory = Factory(proxies: ["172.18.0.2"]);
        using var client = factory.CreateClient();

        // The trusted proxy added the real caller (192.168.1.50) after entries it cannot vouch for.
        var response = await SendAsync(client, HttpMethod.Get, AnyMessage, "172.18.0.2", MailgateFactory.KeyA, ("X-Forwarded-For", chain));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Headers_the_proxy_adds_that_are_not_used_for_the_address_do_not_get_a_proxied_request_refused()
    {
        using var factory = Factory(proxies: ["172.18.0.2"]);
        using var client = factory.CreateClient();

        var response = await SendAsync(
            client,
            HttpMethod.Get,
            AnyMessage,
            "172.18.0.2",
            MailgateFactory.KeyA,
            ("X-Forwarded-For", "192.168.1.50"),
            ("X-Forwarded-Proto", "https"),
            ("X-Forwarded-Scheme", "https"),
            ("X-Real-IP", "192.168.1.50"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); // reached the API
    }

    [Fact]
    public async Task The_openapi_description_is_off_by_default_and_follows_the_network_check_when_enabled()
    {
        using var off = Factory();
        using var offClient = off.CreateClient();
        using var on = Factory(openApi: true);
        using var onClient = on.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(offClient, HttpMethod.Get, "/openapi/v1.json", Insider, apiKey: null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(onClient, HttpMethod.Get, "/openapi/v1.json", Insider, apiKey: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(onClient, HttpMethod.Get, "/openapi/v1.json", Outsider, apiKey: null)).StatusCode);
    }

    [Theory]
    [InlineData(Insider)]
    [InlineData(Outsider)]
    public async Task Every_response_has_the_security_headers_and_no_server_header(string caller)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Get, AnyMessage, caller);

        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Contains("default-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.False(response.Headers.Contains("Server"));
    }

    [Fact]
    public async Task A_refused_request_is_logged_with_the_address_but_never_the_key_or_the_headers()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        await SendAsync(client, HttpMethod.Post, "/v1/emails", Outsider, MailgateFactory.KeyA, ("X-Custom-Secret", "super-secret-header-value"));
        await SendAsync(client, HttpMethod.Get, AnyMessage, Insider, MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"));

        var refusals = factory.Logs.Lines.Where(l => l.Contains("refused", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(2, refusals.Count);
        Assert.Contains(refusals, l => l.Contains(Outsider));
        Assert.Contains(refusals, l => l.Contains("forwarding", StringComparison.OrdinalIgnoreCase));
        foreach (var line in factory.Logs.Lines)
        {
            Assert.DoesNotContain(MailgateFactory.KeyA, line);
            Assert.DoesNotContain("super-secret-header-value", line);
        }
    }

    [Fact]
    public async Task Opening_the_api_to_every_network_is_possible_only_explicitly_and_logs_a_warning()
    {
        using var factory = Factory(allowed: ["0.0.0.0/0", "::/0"]);
        using var client = factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Get, AnyMessage, Outsider);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(factory.Logs.Lines, l => l.StartsWith("Warning|") && l.Contains("every network", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_default_configuration_does_not_log_the_open_warning()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        await SendAsync(client, HttpMethod.Get, AnyMessage, Insider);

        Assert.DoesNotContain(factory.Logs.Lines, l => l.Contains("every network", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("203.0.113.0/24,198.51.100.0/24")]
    [InlineData("203.0.113.0/24;198.51.100.0/24")]
    [InlineData("203.0.113.0/24 198.51.100.0/24")]
    [InlineData("  203.0.113.0/24 ,  198.51.100.0/24  ")]
    public async Task Networks_can_be_given_as_one_separated_value_like_an_environment_variable(string value)
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Access:AllowedNetworks"] = value;
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, AnyMessage, "203.0.113.40")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, AnyMessage, "198.51.100.40")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, AnyMessage, Insider)).StatusCode);
    }

    [Fact]
    public async Task An_empty_value_means_not_set_so_the_defaults_and_no_trusted_proxy_apply()
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Access:AllowedNetworks"] = "";
        factory.ExtraSettings["Mailgate:Access:TrustedProxies"] = "  ";
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, AnyMessage, Insider)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, AnyMessage, Insider, MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"))).StatusCode);
    }

    [Fact]
    public async Task A_trusted_proxy_can_be_given_as_one_separated_value_too()
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Access:TrustedProxies"] = "172.18.0.2, 172.19.0.0/16";
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, AnyMessage, "172.19.4.4", MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, AnyMessage, "172.18.0.2", MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, AnyMessage, "172.20.0.2", MailgateFactory.KeyA, ("X-Forwarded-For", "192.168.1.50"))).StatusCode);
    }
}
