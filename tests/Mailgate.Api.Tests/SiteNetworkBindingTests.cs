using System.Net;
using System.Net.Http.Json;
using Mailgate.Core.Sites;

namespace Mailgate.Api.Tests;

public class SiteNetworkBindingTests
{
    private const string BoundKey = "key-for-the-site-bound-to-one-address-0123456789";
    private const string Bound = "192.168.1.10";
    private const string OtherLocal = "192.168.1.11";

    private static MailgateFactory Factory(params string[] networks)
    {
        var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Sites:3:Id"] = "site-bound";
        factory.ExtraSettings["Mailgate:Sites:3:DisplayName"] = "Bound";
        factory.ExtraSettings["Mailgate:Sites:3:ApiKeySha256"] = ApiKeyAuthenticator.Hash(BoundKey);
        factory.ExtraSettings["Mailgate:Sites:3:RatePerMinute"] = "100";
        factory.ExtraSettings["Mailgate:Sites:3:FromAddress"] = "no-reply@bound.test";
        for (var i = 0; i < networks.Length; i++)
        {
            factory.ExtraSettings[$"Mailgate:Sites:3:AllowedNetworks:{i}"] = networks[i];
        }

        return factory;
    }

    /// <summary>The body with the per-request trace id removed (it differs on every answer by design).</summary>
    private static async Task<string> WithoutTraceIdAsync(HttpResponseMessage response)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        json.Remove("traceId");
        return json.ToJsonString();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string from, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hi", textBody = "Hi" }),
        };
        request.Headers.Add(SimulatedCallerStartupFilter.Header, from);
        request.Headers.Add("X-Api-Key", key);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task A_bound_sites_key_works_from_its_own_address_only()
    {
        using var factory = Factory(Bound);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, Bound, BoundKey)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, OtherLocal, BoundKey)).StatusCode);
        Assert.Single(factory.Queue.Messages);
    }

    [Fact]
    public async Task A_bound_site_can_have_a_range_and_several_entries()
    {
        using var factory = Factory("10.1.0.0/16", Bound);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "10.1.5.5", BoundKey)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, Bound, BoundKey)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, "10.2.0.1", BoundKey)).StatusCode);
    }

    [Fact]
    public async Task From_the_wrong_address_the_answer_is_exactly_what_an_unknown_key_gets()
    {
        using var factory = Factory(Bound);
        using var client = factory.CreateClient();

        var wrongPlace = await PostAsync(client, OtherLocal, BoundKey);
        var unknownKey = await PostAsync(client, OtherLocal, "not-a-key-at-all");

        Assert.Equal(unknownKey.StatusCode, wrongPlace.StatusCode);
        Assert.Equal(await WithoutTraceIdAsync(unknownKey), await WithoutTraceIdAsync(wrongPlace));
    }

    [Fact]
    public async Task Sites_without_a_binding_still_work_from_any_allowed_address_and_other_sites_are_unaffected()
    {
        using var factory = Factory(Bound);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, OtherLocal, MailgateFactory.KeyA)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "10.9.9.9", MailgateFactory.KeyB)).StatusCode);
    }

    [Fact]
    public async Task Wrong_address_attempts_count_as_unauthenticated_requests_for_rate_limiting()
    {
        using var factory = Factory(Bound);
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 35; i++)
        {
            statuses.Add((await PostAsync(client, OtherLocal, BoundKey)).StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        // the real owner of that key, from the right address, is not locked out by the attacker's attempts
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, Bound, BoundKey)).StatusCode);
    }

    [Fact]
    public async Task A_refused_key_is_logged_with_the_site_and_the_address_but_never_the_key()
    {
        using var factory = Factory(Bound);
        using var client = factory.CreateClient();

        await PostAsync(client, OtherLocal, BoundKey);

        var line = Assert.Single(factory.Logs.Lines, l => l.Contains("site-bound") && l.Contains(OtherLocal));
        Assert.StartsWith("Warning|", line);
        Assert.All(factory.Logs.Lines, l => Assert.DoesNotContain(BoundKey, l));
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/40")]
    public void An_invalid_entry_stops_start_up_naming_the_site_and_the_entry(string entry)
    {
        var factory = Factory(entry);

        using (factory)
        {
            var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

            var text = string.Join(" ", Chain(error).Select(e => e.Message));
            Assert.Contains("site-bound", text);
            Assert.Contains("AllowedNetworks", text);
            Assert.Contains(entry, text);
        }
    }

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            yield return e;
            if (e.InnerException is null)
            {
                yield break;
            }
        }
    }
}
