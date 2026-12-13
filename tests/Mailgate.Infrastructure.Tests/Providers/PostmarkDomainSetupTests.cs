using System.Net;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>PMK-012, PMK-013: Postmark's Domains API with the account token, through a fake HTTP handler.</summary>
public class PostmarkDomainSetupTests
{
    private const string ServerToken = "not-a-real-postmark-server-token";
    private const string AccountToken = "not-a-real-postmark-account-token";
    private const string List = "/domains?count=500&offset=0";

    private const string Domain = """
        {"Name":"example.test","DKIMVerified":false,"DKIMHost":"","DKIMTextValue":"","DKIMPendingHost":"20131031155228pm._domainkey.example.test",
         "DKIMPendingTextValue":"k=rsa; p=MIGf","ReturnPathDomain":"pm-bounces.example.test","ReturnPathDomainVerified":false,
         "ReturnPathDomainCNAMEValue":"pm.mtasv.net","SPFHost":"example.test","SPFTextValue":"v=spf1 a mx include:spf.mtasv.net ~all","ID":36736}
        """;

    private static IDomainSetup Setup(DomainApi api) =>
        new PostmarkAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string> { ["ServerToken"] = ServerToken, [HttpProviderAdapter.DomainKeyField] = AccountToken })!;

    [Fact]
    public void Without_the_account_token_there_is_no_domain_setup() =>
        Assert.Null(new PostmarkAdapter(() => new HttpClient()).CreateDomainSetup(new Dictionary<string, string> { ["ServerToken"] = ServerToken }));

    [Fact]
    public async Task A_domain_not_in_the_list_is_not_added_and_the_account_token_is_used()
    {
        var api = new DomainApi().On("GET", List, """{"TotalCount":1,"Domains":[{"Name":"other.test","ID":1}]}""");

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal(AccountToken, api.Handler.Requests[0].Headers.GetValues("X-Postmark-Account-Token").Single());
        Assert.False(api.Handler.Requests[0].Headers.Contains("X-Postmark-Server-Token"));
    }

    [Fact]
    public async Task Adding_asks_for_a_return_path_and_gives_the_pending_dkim_key_and_the_cname_but_no_spf()
    {
        var api = new DomainApi().On("POST", "/domains", Domain);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"Name":"example.test","ReturnPathDomain":"pm-bounces.example.test"}""", api.BodyOf("POST", "/domains"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [("TXT", "20131031155228pm._domainkey.example.test", "k=rsa; p=MIGf", "DKIM"), ("CNAME", "pm-bounces.example.test", "pm.mtasv.net", "Return path")],
            DomainApi.Records(status));
    }

    [Fact]
    public async Task Adding_a_domain_that_exists_finds_and_reads_it()
    {
        var api = new DomainApi()
            .On("POST", "/domains", """{"ErrorCode":512,"Message":"Domain already exists."}""", HttpStatusCode.UnprocessableEntity)
            .On("GET", List, """{"TotalCount":1,"Domains":[{"Name":"example.test","ID":36736}]}""")
            .On("GET", "/domains/36736", Domain);

        Assert.Equal(DomainState.Pending, (await Setup(api).AddAsync("example.test")).State);
    }

    [Fact]
    public async Task Checking_verifies_dkim_and_the_return_path_then_reads_the_state()
    {
        var verified = Domain.Replace("\"DKIMVerified\":false", "\"DKIMVerified\":true", StringComparison.Ordinal)
            .Replace("\"ReturnPathDomainVerified\":false", "\"ReturnPathDomainVerified\":true", StringComparison.Ordinal)
            .Replace("\"DKIMHost\":\"\"", "\"DKIMHost\":\"20131031155228pm._domainkey.example.test\"", StringComparison.Ordinal)
            .Replace("\"DKIMTextValue\":\"\"", "\"DKIMTextValue\":\"k=rsa; p=MIGf\"", StringComparison.Ordinal)
            .Replace("\"DKIMPendingHost\":\"20131031155228pm._domainkey.example.test\"", "\"DKIMPendingHost\":\"\"", StringComparison.Ordinal);
        var api = new DomainApi()
            .On("GET", List, """{"TotalCount":1,"Domains":[{"Name":"example.test","ID":36736}]}""")
            .On("PUT", "/domains/36736/verifyDkim", Domain)
            .On("PUT", "/domains/36736/verifyReturnPath", Domain)
            .On("GET", "/domains/36736", verified);

        var status = await Setup(api).VerifyAsync("example.test");

        Assert.Equal(DomainState.Verified, status.State);
        Assert.Equal(("TXT", "20131031155228pm._domainkey.example.test", "k=rsa; p=MIGf", "DKIM"), DomainApi.Records(status)[0]);
    }

    [Fact]
    public async Task Errors_name_the_error_code_without_the_token()
    {
        var api = new DomainApi().On("POST", "/domains", $$"""{"ErrorCode":516,"Message":"Name format is invalid for {{AccountToken}}."}""", HttpStatusCode.UnprocessableEntity);
        var refused = new DomainApi().On("GET", List, """{"ErrorCode":10,"Message":"Bad or missing API token"}""", HttpStatusCode.Unauthorized);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Contains("HTTP 422: ErrorCode 516 Name format is invalid for [removed].", status.Detail);
        Assert.Contains("refused the key", (await Setup(refused).GetAsync("example.test")).Detail);
    }
}
