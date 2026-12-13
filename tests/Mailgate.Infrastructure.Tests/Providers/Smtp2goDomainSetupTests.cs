using System.Net;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>SGO-014, SGO-015: SMTP2GO's sender domain API, through a fake HTTP handler.</summary>
public class Smtp2goDomainSetupTests
{
    private const string Key = "api-NOTAREALSMTP2GOKEY";

    private const string Domains = """
        {"request_id":"e023","data":{"domains":[{"domain":{"fulldomain":"example.test","dkim_selector":"s123456","dkim_verified":false,"dkim_value":"dkim.smtp2go.net",
          "rpath_selector":"em123456","rpath_verified":false,"rpath_value":"return.smtp2go.net"},
          "trackers":[{"fulldomain":"link.example.test","cname_verified":false,"cname_value":"track.smtp2go.net","enabled":false}]}]}}
        """;

    private static IDomainSetup Setup(DomainApi api) =>
        new Smtp2goAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = Key })!;

    [Fact]
    public async Task A_domain_not_in_the_view_is_not_added_and_the_key_is_sent_in_its_header()
    {
        var api = new DomainApi().On("POST", "/v3/domain/view", """{"request_id":"1","data":{"domains":[]}}""");

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal("""{"domain":"example.test"}""", api.BodyOf("POST", "/v3/domain/view"));
        Assert.Equal(Key, api.Handler.Requests[0].Headers.GetValues("X-Smtp2go-Api-Key").Single());
    }

    [Fact]
    public async Task Adding_returns_the_dkim_and_return_path_cnames()
    {
        var api = new DomainApi().On("POST", "/v3/domain/add", Domains);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"domain":"example.test","auto_verify":true}""", api.BodyOf("POST", "/v3/domain/add"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [("CNAME", "s123456._domainkey.example.test", "dkim.smtp2go.net", "DKIM"), ("CNAME", "em123456.example.test", "return.smtp2go.net", "Return path")],
            DomainApi.Records(status));
    }

    [Fact]
    public async Task Adding_a_domain_smtp2go_has_already_reads_it()
    {
        var api = new DomainApi()
            .On("POST", "/v3/domain/add", """{"request_id":"2","data":{"error":"Domain already exists","error_code":"E_ApiResponseCodes.NON_VALIDATING_IN_PAYLOAD"}}""", HttpStatusCode.BadRequest)
            .On("POST", "/v3/domain/view", Domains);

        Assert.Equal(DomainState.Pending, (await Setup(api).AddAsync("example.test")).State);
    }

    [Fact]
    public async Task Checking_verifies_when_dkim_and_return_path_are_both_verified()
    {
        var api = new DomainApi().On("POST", "/v3/domain/verify", Domains.Replace("\"verified\":false", "x", StringComparison.Ordinal)
            .Replace("\"dkim_verified\":false", "\"dkim_verified\":true", StringComparison.Ordinal)
            .Replace("\"rpath_verified\":false", "\"rpath_verified\":true", StringComparison.Ordinal));

        Assert.Equal(DomainState.Verified, (await Setup(api).VerifyAsync("example.test")).State);
    }

    [Fact]
    public async Task A_key_without_the_domain_endpoints_is_a_refused_key()
    {
        var api = new DomainApi().On("POST", "/v3/domain/view",
            """{"request_id":"3","data":{"error":"You do not have permission to access this API endpoint","error_code":"E_ApiResponseCodes.ENDPOINT_PERMISSION_DENIED"}}""",
            HttpStatusCode.BadRequest);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.Failed, status.State);
        Assert.Contains("may not manage domains", status.Detail);
    }

    [Fact]
    public async Task Another_error_names_smtp2gos_message_without_the_key()
    {
        var api = new DomainApi().On("POST", "/v3/domain/add", $$$"""{"data":{"error":"Key {{{Key}}} broke","error_code":"E_ApiResponseCodes.API_EXCEPTION"}}""", HttpStatusCode.InternalServerError);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Contains("HTTP 500: Key [removed] broke", status.Detail);
    }
}
