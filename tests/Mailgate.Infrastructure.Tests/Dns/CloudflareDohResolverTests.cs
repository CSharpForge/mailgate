using System.Net;
using System.Text;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Dns;
using Mailgate.Infrastructure.Tests.Providers;

namespace Mailgate.Infrastructure.Tests.Dns;

/// <summary>DOM-018: public DNS through Cloudflare's DNS-over-HTTPS JSON API, against answers in the form it gives (checked live 2026-12-18).</summary>
public class CloudflareDohResolverTests
{
    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/dns-json") };

    private static (CloudflareDohResolver Dns, FakeHttpHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHttpHandler((request, _) => respond(request));
        return (new CloudflareDohResolver(() => new HttpClient(handler)), handler);
    }

    [Fact]
    public async Task Asks_the_JSON_endpoint_with_the_name_type_and_accept_header()
    {
        var (dns, handler) = Create(_ => Json("""{"Status":0,"Question":[{"name":"example.test","type":16}]}"""));

        await dns.LookupAsync("_dmarc.example.test", "TXT");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://cloudflare-dns.com/dns-query?name=_dmarc.example.test&type=TXT", request.RequestUri!.ToString());
        Assert.Equal("application/dns-json", Assert.Single(request.Headers.Accept).MediaType);
    }

    [Fact]
    public async Task TXT_answers_are_unquoted_and_joined_and_other_types_in_the_answer_are_left_out()
    {
        var (dns, _) = Create(_ => Json("""
            {"Status":0,"TC":false,"RD":true,"RA":true,"AD":false,"CD":false,"Question":[{"name":"_dmarc.example.test","type":16}],
             "Answer":[{"name":"_dmarc.example.test","type":5,"TTL":300,"data":"dmarc.mail.test."},
                       {"name":"dmarc.mail.test","type":16,"TTL":300,"data":"\"v=DMARC1; p=none\""},
                       {"name":"dmarc.mail.test","type":16,"TTL":300,"data":"\"v=DKIM1; p=AAAA\" \"BBBB\""},
                       {"name":"dmarc.mail.test","type":16,"TTL":300,"data":"\"say \\\"hi\\\"\""}]}
            """));

        var lookup = await dns.LookupAsync("_dmarc.example.test", "TXT");

        Assert.Equal(DnsLookupStatus.Found, lookup.Status);
        Assert.Equal(["v=DMARC1; p=none", "v=DKIM1; p=AAAABBBB", "say \"hi\""], lookup.Values);
    }

    [Fact]
    public async Task CNAME_and_MX_answers_are_their_targets_in_lower_case_without_the_final_dot()
    {
        var (dns, _) = Create(request => request.RequestUri!.Query.Contains("type=MX", StringComparison.Ordinal)
            ? Json("""{"Status":0,"Answer":[{"name":"bounce.example.test","type":15,"TTL":300,"data":"10 MX.Beta.test."}]}""")
            : Json("""{"Status":0,"Answer":[{"name":"s1._domainkey.example.test","type":5,"TTL":300,"data":"S1.DKIM.Alpha.test."}]}"""));

        Assert.Equal(["s1.dkim.alpha.test"], (await dns.LookupAsync("s1._domainkey.example.test", "CNAME")).Values);
        Assert.Equal(["mx.beta.test"], (await dns.LookupAsync("bounce.example.test", "MX")).Values);
    }

    [Fact]
    public async Task No_answer_is_no_records_and_NXDOMAIN_is_a_missing_name()
    {
        var (dns, _) = Create(request => request.RequestUri!.Query.Contains("gone", StringComparison.Ordinal)
            ? Json("""{"Status":3,"Authority":[{"name":"test","type":6,"TTL":900,"data":"a.root. b.root. 1 2 3 4 5"}]}""")
            : Json("""{"Status":0,"Authority":[{"name":"example.test","type":6,"TTL":1800,"data":"ns.test. dns.test. 1 2 3 4 5"}]}"""));

        var none = await dns.LookupAsync("example.test", "TXT");
        var gone = await dns.LookupAsync("gone.example.test", "TXT");

        Assert.Equal((DnsLookupStatus.NoRecords, true), (none.Status, none.IsVoid));
        Assert.Equal((DnsLookupStatus.NameMissing, true), (gone.Status, gone.IsVoid));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"Status":2}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"Answer":"nope"}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"Invalid type"}""")]
    [InlineData(HttpStatusCode.GatewayTimeout, "")]
    public async Task Any_other_status_HTTP_error_or_unreadable_answer_is_a_failed_lookup(HttpStatusCode status, string body)
    {
        var (dns, _) = Create(_ => Json(body, status));

        var lookup = await dns.LookupAsync("example.test", "TXT");

        Assert.Equal(DnsLookupStatus.Failed, lookup.Status);
        Assert.False(string.IsNullOrWhiteSpace(lookup.Error));
    }

    [Fact]
    public async Task A_network_error_or_timeout_is_a_failed_lookup_but_a_cancellation_is_not_swallowed()
    {
        var (dns, _) = Create(_ => throw new HttpRequestException("no route"));
        var (slow, _) = Create(_ => throw new TaskCanceledException("timed out"));

        Assert.Equal(DnsLookupStatus.Failed, (await dns.LookupAsync("example.test", "TXT")).Status);
        Assert.Equal(DnsLookupStatus.Failed, (await slow.LookupAsync("example.test", "TXT")).Status);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.LookupAsync("example.test", "TXT", cancelled.Token));
    }

    [Theory]
    [InlineData("A")]
    [InlineData("")]
    public async Task Only_TXT_CNAME_and_MX_can_be_asked_for(string type)
    {
        var (dns, handler) = Create(_ => Json("""{"Status":0}"""));

        await Assert.ThrowsAsync<ArgumentException>(() => dns.LookupAsync("example.test", type));
        Assert.Empty(handler.Requests);
    }
}
