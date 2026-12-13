using System.Net;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>AHS-013, AHS-014: AhaSend's domains API with the domain setup key, through a fake HTTP handler.</summary>
public class AhaSendDomainSetupTests
{
    private const string Account = "0a1b2c3d-0000-4000-8000-000000000001";
    private const string SendKey = "aha-sk-not-a-real-sending-key";
    private const string DomainKey = "aha-sk-not-a-real-domain-key";
    private const string Path = "/v2/accounts/" + Account + "/domains/example.test";

    private const string Domain = """
        {"object":"domain","id":"5b8f","domain":"example.test","dns_valid":false,"dns_records":[
          {"type":"CNAME","label":"Return path","host":"aharp.example.test","content":"rp.ahasend.com","required":true,"propagated":false},
          {"type":"CNAME","label":"DKIM","host":"managed._domainkey.example.test","content":"dkim1.ahasend.com","required":true,"propagated":false},
          {"type":"TXT","label":"DMARC","host":"_dmarc.example.test","content":"v=DMARC1; p=none","required":true,"propagated":false},
          {"type":"CNAME","label":"Tracking","host":"click.example.test","content":"track.ahasend.com","required":false,"propagated":false}]}
        """;

    private static IDomainSetup Setup(DomainApi api) =>
        new AhaSendAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string>
        {
            ["AccountId"] = Account, ["ApiKey"] = SendKey, [HttpProviderAdapter.DomainKeyField] = DomainKey,
        })!;

    [Fact]
    public void Without_the_domain_setup_key_there_is_no_domain_setup() =>
        Assert.Null(new AhaSendAdapter(() => new HttpClient()).CreateDomainSetup(new Dictionary<string, string> { ["AccountId"] = Account, ["ApiKey"] = SendKey }));

    [Fact]
    public async Task A_domain_ahasend_does_not_have_is_not_added_and_the_domain_key_is_used()
    {
        var api = new DomainApi().On("GET", Path, """{"message":"domain not found"}""", HttpStatusCode.NotFound);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal("Bearer " + DomainKey, api.Handler.Requests[0].Headers.Authorization!.ToString());
        Assert.Equal("https://api.ahasend.com" + Path, api.Handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task Adding_returns_only_the_required_records()
    {
        var api = new DomainApi().On("POST", "/v2/accounts/" + Account + "/domains", Domain, HttpStatusCode.Created);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"domain":"example.test"}""", api.BodyOf("POST", "/v2/accounts/" + Account + "/domains"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [
                ("CNAME", "aharp.example.test", "rp.ahasend.com", "Return path"),
                ("CNAME", "managed._domainkey.example.test", "dkim1.ahasend.com", "DKIM"),
                ("TXT", "_dmarc.example.test", "v=DMARC1; p=none", "DMARC"),
            ],
            DomainApi.Records(status));
    }

    [Fact]
    public async Task Adding_a_domain_that_exists_reads_it()
    {
        var api = new DomainApi()
            .On("POST", "/v2/accounts/" + Account + "/domains", """{"message":"domain already exists"}""", HttpStatusCode.Conflict)
            .On("GET", Path, Domain);

        Assert.Equal(DomainState.Pending, (await Setup(api).AddAsync("example.test")).State);
    }

    [Fact]
    public async Task Checking_runs_the_dns_check_and_a_valid_domain_is_verified()
    {
        var api = new DomainApi().On("POST", Path + "/check-dns", Domain.Replace("\"dns_valid\":false", "\"dns_valid\":true", StringComparison.Ordinal));

        Assert.Equal(DomainState.Verified, (await Setup(api).VerifyAsync("example.test")).State);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "refused the key")]
    [InlineData(HttpStatusCode.BadRequest, "HTTP 400: invalid [removed]")]
    public async Task Errors_fail_without_the_key(HttpStatusCode code, string expected)
    {
        var api = new DomainApi().On("GET", Path, $$"""{"message":"invalid {{DomainKey}}"}""", code);

        Assert.Contains(expected, (await Setup(api).GetAsync("example.test")).Detail);
    }
}
