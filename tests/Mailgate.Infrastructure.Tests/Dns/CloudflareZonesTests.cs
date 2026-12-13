using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Dns;
using Mailgate.Infrastructure.Tests.Providers;

namespace Mailgate.Infrastructure.Tests.Dns;

/// <summary>DOM-011, DOM-012, DOM-015, DOM-016: the Cloudflare client, through a fake HTTP handler.</summary>
public class CloudflareZonesTests
{
    private const string Token = "not-a-real-cloudflare-token-0123";
    private static readonly DnsZone Zone = new("zone-1", "example.test");

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (CloudflareZones Zones, FakeHttpHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHttpHandler((request, _) => respond(request));
        var http = new HttpClient(handler) { BaseAddress = CloudflareZonesFactory.BaseAddress };
        return (new CloudflareZones(http, Token), handler);
    }

    [Fact]
    public async Task The_zone_is_found_for_the_domain_or_its_nearest_parent()
    {
        var (zones, handler) = Create(request => request.RequestUri!.Query.Contains("name=example.test", StringComparison.Ordinal)
            ? Json("""{"success":true,"result":[{"id":"zone-1","name":"example.test"}]}""")
            : Json("""{"success":true,"result":[]}"""));

        var zone = await zones.FindZoneAsync("mail.example.test");

        Assert.Equal(Zone, zone);
        Assert.Equal(["https://api.cloudflare.com/client/v4/zones?name=mail.example.test", "https://api.cloudflare.com/client/v4/zones?name=example.test"],
            handler.Requests.Select(r => r.RequestUri!.ToString()));
        Assert.All(handler.Requests, r => Assert.Equal("Bearer " + Token, r.Headers.Authorization!.ToString()));
    }

    [Fact]
    public async Task No_zone_the_token_can_see_is_null()
    {
        var (zones, handler) = Create(_ => Json("""{"success":true,"result":[]}"""));

        Assert.Null(await zones.FindZoneAsync("example.test"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Records_at_a_name_are_listed()
    {
        var (zones, handler) = Create(_ => Json("""
            {"success":true,"result":[
              {"id":"r1","type":"TXT","name":"example.test","content":"\"v=spf1 ~all\""},
              {"id":"r2","type":"MX","name":"example.test","content":"mx00.ionos.com","priority":10}]}
            """));

        var records = await zones.ListAsync(Zone, "example.test");

        Assert.Equal([new ZoneRecord("r1", "TXT", "example.test", "\"v=spf1 ~all\""), new ZoneRecord("r2", "MX", "example.test", "mx00.ionos.com", 10)], records);
        Assert.Equal("https://api.cloudflare.com/client/v4/zones/zone-1/dns_records?name=example.test&per_page=100", handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task A_cname_is_added_dns_only_with_automatic_ttl_and_a_comment()
    {
        var (zones, handler) = Create(_ => Json("""{"success":true,"result":{"id":"new"}}"""));

        await zones.AddAsync(Zone, new DnsRecord("CNAME", "pm-bounces.example.test", "pm.mtasv.net"), "Added by mailgate for postmark");

        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var root = body.RootElement;
        Assert.Equal("CNAME", root.GetProperty("type").GetString());
        Assert.Equal("pm-bounces.example.test", root.GetProperty("name").GetString());
        Assert.Equal("pm.mtasv.net", root.GetProperty("content").GetString());
        Assert.Equal(1, root.GetProperty("ttl").GetInt32());
        Assert.False(root.GetProperty("proxied").GetBoolean());
        Assert.Equal("Added by mailgate for postmark", root.GetProperty("comment").GetString());
    }

    [Fact]
    public async Task A_long_txt_value_is_quoted_in_strings_of_at_most_255_characters()
    {
        var value = new string('a', 300) + "\"q";
        var (zones, handler) = Create(_ => Json("""{"success":true,"result":{"id":"new"}}"""));

        await zones.AddAsync(Zone, new DnsRecord("TXT", "k._domainkey.example.test", value), "c");

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var content = body.RootElement.GetProperty("content").GetString()!;
        Assert.Equal("\"" + new string('a', 255) + "\" \"" + new string('a', 45) + "\\\"q\"", content);
        Assert.False(body.RootElement.TryGetProperty("proxied", out _));
        Assert.Equal(value, DnsNames.TxtValue(content));
    }

    [Fact]
    public async Task An_mx_record_carries_its_priority()
    {
        var (zones, handler) = Create(_ => Json("""{"success":true,"result":{"id":"new"}}"""));

        await zones.AddAsync(Zone, new DnsRecord("MX", "send.example.test", "feedback.example.net", 10), "c");

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal(10, body.RootElement.GetProperty("priority").GetInt32());
    }

    [Fact]
    public async Task An_update_changes_only_the_content_of_that_record()
    {
        var (zones, handler) = Create(_ => Json("""{"success":true,"result":{"id":"r1"}}"""));

        await zones.UpdateAsync(Zone, "r1", new DnsRecord("TXT", "example.test", "v=spf1 include:a ~all"));

        Assert.Equal(HttpMethod.Patch, handler.Requests[0].Method);
        Assert.Equal("https://api.cloudflare.com/client/v4/zones/zone-1/dns_records/r1", handler.Requests[0].RequestUri!.ToString());
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal(["content"], body.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("\"v=spf1 include:a ~all\"", body.RootElement.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"success":false,"errors":[{"code":10000,"message":"Authentication error"}]}""", "refused the token")]
    [InlineData(HttpStatusCode.BadRequest, """{"success":false,"errors":[{"code":81057,"message":"Record already exists."}]}""", "Record already exists. (code 81057)")]
    [InlineData(HttpStatusCode.OK, """{"success":false,"errors":[]}""", "HTTP 200")]
    [InlineData(HttpStatusCode.BadGateway, "<html>bad gateway</html>", "could not read")]
    public async Task Errors_become_a_message_without_the_token(HttpStatusCode status, string body, string expected)
    {
        var (zones, _) = Create(_ => Json(body.Replace("Authentication error", "Authentication error " + Token, StringComparison.Ordinal), status));

        var ex = await Assert.ThrowsAsync<DnsZoneException>(() => zones.AddAsync(Zone, new DnsRecord("TXT", "example.test", "x"), "c"));

        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
    }

    [Fact]
    public async Task A_network_error_and_a_timeout_become_messages_and_cancellation_propagates()
    {
        var (network, _) = Create(_ => throw new HttpRequestException("down"));
        var (slow, _) = Create(_ => throw new TaskCanceledException("timeout"));
        var (cancelled, _) = Create(_ => throw new OperationCanceledException());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Assert.Contains("network", (await Assert.ThrowsAsync<DnsZoneException>(() => network.FindZoneAsync("example.test"))).Message);
        Assert.Contains("in time", (await Assert.ThrowsAsync<DnsZoneException>(() => slow.FindZoneAsync("example.test"))).Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.FindZoneAsync("example.test", cts.Token));
    }

    [Fact]
    public void The_client_has_no_way_to_delete_a_record() =>
        Assert.DoesNotContain(typeof(IDnsZones).GetMethods(), m => m.Name.Contains("Delete", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("Remove", StringComparison.OrdinalIgnoreCase));
}
