using System.Net;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>RSD-013, RSD-014: Resend's domains API with the domain setup key, through a fake HTTP handler.</summary>
public class ResendDomainSetupTests
{
    private const string SendKey = "re_not_a_real_sending_key";
    private const string FullKey = "re_not_a_real_full_access_key";
    private const string Id = "d91cd9bd-1176-453e-8fc1-35364d380206";

    private const string List = """{"object":"list","has_more":false,"data":[{"id":"d91cd9bd-1176-453e-8fc1-35364d380206","name":"example.test","status":"not_started"}]}""";
    private const string Domain = """
        {"object":"domain","id":"d91cd9bd-1176-453e-8fc1-35364d380206","name":"example.test","status":"not_started","records":[
          {"record":"SPF","name":"send","type":"MX","ttl":"Auto","status":"not_started","value":"feedback-smtp.us-east-1.amazonses.com","priority":10},
          {"record":"SPF","name":"send","value":"\"v=spf1 include:amazonses.com ~all\"","type":"TXT","ttl":"Auto","status":"not_started"},
          {"record":"DKIM","name":"resend._domainkey","value":"p=MIGf","type":"TXT","status":"not_started","ttl":"Auto"},
          {"record":"Tracking","name":"links.example.test","type":"CNAME","value":"links1.resend-dns.com","ttl":"Auto","status":"not_started"}]}
        """;

    private static IDomainSetup Setup(DomainApi api) =>
        new ResendAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = SendKey, [HttpProviderAdapter.DomainKeyField] = FullKey })!;

    [Fact]
    public void Without_the_domain_setup_key_there_is_no_domain_setup()
    {
        var adapter = new ResendAdapter(() => new HttpClient());

        Assert.True(adapter.CanSetUpDomains);
        Assert.Null(adapter.CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = SendKey }));
        Assert.Contains(adapter.Fields, f => f.Key == HttpProviderAdapter.DomainKeyField && f.Secret && f.Optional);
    }

    [Fact]
    public async Task A_domain_not_in_the_list_is_not_added_and_the_full_access_key_is_used()
    {
        var api = new DomainApi().On("GET", "/domains?limit=100", """{"object":"list","has_more":false,"data":[]}""");

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal("Bearer " + FullKey, api.Handler.Requests[0].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Adding_posts_the_name_and_reads_the_records_without_link_tracking()
    {
        var api = new DomainApi()
            .On("POST", "/domains", Domain, HttpStatusCode.Created)
            .On("GET", "/domains/" + Id, Domain);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"name":"example.test"}""", api.BodyOf("POST", "/domains"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [("MX", "send", "feedback-smtp.us-east-1.amazonses.com", "SPF"), ("TXT", "send", "\"v=spf1 include:amazonses.com ~all\"", "SPF"), ("TXT", "resend._domainkey", "p=MIGf", "DKIM")],
            DomainApi.Records(status));
        Assert.Equal(10, status.Records[0].Record.Priority);
    }

    [Fact]
    public async Task Adding_a_domain_resend_has_already_finds_it()
    {
        var api = new DomainApi()
            .On("POST", "/domains", """{"statusCode":403,"name":"validation_error","message":"The example.test domain has been registered already."}""", HttpStatusCode.Forbidden)
            .On("GET", "/domains?limit=100", List)
            .On("GET", "/domains/" + Id, Domain);

        Assert.Equal(DomainState.Pending, (await Setup(api).AddAsync("example.test")).State);
    }

    [Fact]
    public async Task Checking_asks_resend_to_verify_then_reads_the_state()
    {
        var api = new DomainApi()
            .On("GET", "/domains?limit=100", List)
            .On("POST", $"/domains/{Id}/verify", """{"object":"domain","id":"d91cd9bd-1176-453e-8fc1-35364d380206"}""")
            .On("GET", "/domains/" + Id, Domain.Replace("\"status\":\"not_started\",\"records\"", "\"status\":\"verified\",\"records\"", StringComparison.Ordinal));

        var status = await Setup(api).VerifyAsync("example.test");

        Assert.Equal(DomainState.Verified, status.State);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "refused the key")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "HTTP 422: bad [removed]")]
    public async Task Errors_fail_without_the_key(HttpStatusCode code, string expected)
    {
        var api = new DomainApi().On("GET", "/domains?limit=100", $$"""{"statusCode":{{(int)code}},"message":"bad {{FullKey}}"}""", code);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.Failed, status.State);
        Assert.Contains(expected, status.Detail);
    }
}
