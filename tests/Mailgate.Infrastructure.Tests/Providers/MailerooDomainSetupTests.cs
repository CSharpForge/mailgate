using System.Net;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>MLR-012, MLR-013: Maileroo's Account API with the domain setup key, through a fake HTTP handler.</summary>
public class MailerooDomainSetupTests
{
    private const string SendKey = "not-a-real-maileroo-sending-key";
    private const string AccountKey = "roo_not_a_real_account_key";

    private const string Domain = """
        {"data":{"id":123,"domain_name":"example.test","status":false,"return_path":"bounce","dns_records":{
          "dkim_record":{"host":"smtp._domainkey.example.test","record":"v=DKIM1; p=MIGf","cname_fallback":"","created":false},
          "spf_record":{"host":"example.test","record":"v=spf1 include:spf.maileroo.com ~all","created":false},
          "dmarc_record":{"host":"_dmarc.example.test","record":"v=DMARC1; p=none","created":false},
          "mx_record":{"host":"example.test","record":"mx.maileroo.com","priority":10,"created":false},
          "tracking_record":{"host":"track.example.test","record":"tracking.maileroo.com","created":false}}}}
        """;

    private static string Page(int page, int pages, string domains) =>
        $$$"""{"data":{"domains":[{{{domains}}}],"total":1,"page":{{{page}}},"per_page":25,"total_pages":{{{pages}}}}}""";

    private static IDomainSetup Setup(DomainApi api) =>
        new MailerooAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = SendKey, [HttpProviderAdapter.DomainKeyField] = AccountKey })!;

    [Fact]
    public void Without_the_account_key_there_is_no_domain_setup() =>
        Assert.Null(new MailerooAdapter(() => new HttpClient()).CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = SendKey }));

    [Fact]
    public async Task The_domain_is_looked_for_page_by_page_with_the_account_key()
    {
        var api = new DomainApi()
            .On("GET", "/v1/domains?page=1", Page(1, 2, """{"id":7,"domain_name":"other.test","status":true}"""))
            .On("GET", "/v1/domains?page=2", Page(2, 2, ""));

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal(["GET /v1/domains?page=1", "GET /v1/domains?page=2"], api.Calls);
        Assert.Equal("Bearer " + AccountKey, api.Handler.Requests[0].Headers.Authorization!.ToString());
        Assert.StartsWith("https://api.maileroo.com/v1/", api.Handler.Requests[0].RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adding_returns_the_dkim_spf_and_dmarc_records_but_not_mx_or_tracking()
    {
        var api = new DomainApi()
            .On("POST", "/v1/domains", Domain, HttpStatusCode.Created)
            .On("GET", "/v1/domains/123", Domain);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"type":"custom","domain_name":"example.test"}""", api.BodyOf("POST", "/v1/domains"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [
                ("TXT", "smtp._domainkey.example.test", "v=DKIM1; p=MIGf", "DKIM"),
                ("TXT", "example.test", "v=spf1 include:spf.maileroo.com ~all", "SPF"),
                ("TXT", "_dmarc.example.test", "v=DMARC1; p=none", "DMARC"),
            ],
            DomainApi.Records(status));
    }

    [Fact]
    public async Task Checking_queues_a_scan_and_a_domain_with_status_true_is_verified()
    {
        var api = new DomainApi()
            .On("GET", "/v1/domains?page=1", Page(1, 1, """{"id":123,"domain_name":"example.test","status":true}"""))
            .On("POST", "/v1/domains/123/scan-dns", """{"data":null}""")
            .On("GET", "/v1/domains/123", Domain.Replace("\"status\":false", "\"status\":true", StringComparison.Ordinal));

        var status = await Setup(api).VerifyAsync("example.test");

        Assert.Contains("POST /v1/domains/123/scan-dns", api.Calls);
        Assert.Equal(DomainState.Verified, status.State);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "refused the key")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500: failed for [removed]")]
    public async Task Errors_fail_without_the_key(HttpStatusCode code, string expected)
    {
        var api = new DomainApi().On("GET", "/v1/domains?page=1", $$$"""{"error":{"message":"failed for {{{AccountKey}}}"}}""", code);

        Assert.Contains(expected, (await Setup(api).GetAsync("example.test")).Detail);
    }
}
