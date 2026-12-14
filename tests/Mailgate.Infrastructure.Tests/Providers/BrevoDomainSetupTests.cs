using System.Net;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>BRV-013, BRV-014 and DOM-015: Brevo's sender domains API, through a fake HTTP handler.</summary>
public class BrevoDomainSetupTests
{
    private const string Key = "not-a-real-brevo-key";
    private const string Path = "/v3/senders/domains/example.test";

    private const string Config = """
        {"domain":"example.test","verified":false,"authenticated":false,"dns_records":{
          "brevo_code":{"host_name":"@","type":"TXT","value":"brevo-code=abc123","status":false},
          "dkim_record":{"host_name":"mail._domainkey","type":"TXT","value":"v=DKIM1; k=rsa; p=MIGf","status":false},
          "dmarc_record":{"host_name":"_dmarc","type":"TXT","value":"v=DMARC1; p=none","status":false}}}
        """;

    private static IDomainSetup Setup(DomainApi api) =>
        new BrevoAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = Key })!;

    [Fact]
    public async Task A_domain_brevo_does_not_have_is_not_added()
    {
        var api = new DomainApi().On("GET", Path, """{"code":"document_not_found","message":"Domain does not exist"}""", HttpStatusCode.NotFound);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal(Key, api.Request("GET", Path).Headers.GetValues("api-key").Single());
        Assert.Equal("https://api.brevo.com/v3/senders/domains/example.test", api.Handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task Adding_posts_the_name_and_reads_the_records()
    {
        var api = new DomainApi()
            .On("POST", "/v3/senders/domains", """{"id":5,"domain_name":"example.test","message":"Domain added successfully."}""")
            .On("GET", Path, Config);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"name":"example.test"}""", api.BodyOf("POST", "/v3/senders/domains"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [("TXT", "@", "brevo-code=abc123", "Ownership"), ("TXT", "mail._domainkey", "v=DKIM1; k=rsa; p=MIGf", "DKIM"), ("TXT", "_dmarc", "v=DMARC1; p=none", "DMARC")],
            DomainApi.Records(status));
    }

    [Fact]
    public async Task Every_record_in_dns_records_is_read_including_dkim_cnames_the_docs_do_not_list()
    {
        // Brevo's live API (2026-12-13) asks for two DKIM CNAMEs under keys its reference does not document.
        var api = new DomainApi().On("GET", Path, """
            {"domain":"example.test","verified":false,"authenticated":false,"dns_records":{
              "brevo_code":{"host_name":"@","type":"TXT","value":"brevo-code:abc123","status":false},
              "dkim1Record":{"host_name":"brevo1._domainkey","type":"CNAME","value":"b1.example-test.dkim.brevo.com","status":false},
              "dkim2Record":{"host_name":"brevo2._domainkey","type":"CNAME","value":"b2.example-test.dkim.brevo.com","status":false},
              "dkim_record":{"host_name":"","type":"","value":"","status":false},
              "dmarc_record":{"host_name":"_dmarc","type":"TXT","value":"v=DMARC1; p=none","status":true},
              "note":"not a record"}}
            """);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(
            [
                ("TXT", "@", "brevo-code:abc123", "Ownership"),
                ("CNAME", "brevo1._domainkey", "b1.example-test.dkim.brevo.com", "DKIM"),
                ("CNAME", "brevo2._domainkey", "b2.example-test.dkim.brevo.com", "DKIM"),
                ("TXT", "_dmarc", "v=DMARC1; p=none", "DMARC"),
            ],
            DomainApi.Records(status));
    }

    [Fact]
    public async Task Adding_a_domain_brevo_has_already_reads_it()
    {
        var api = new DomainApi()
            .On("POST", "/v3/senders/domains", """{"code":"Domain already exists in your account","message":"bad request"}""", HttpStatusCode.BadRequest)
            .On("GET", Path, Config);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(3, status.Records.Count);
    }

    [Fact]
    public async Task Checking_asks_brevo_to_authenticate_then_reads_the_state()
    {
        var api = new DomainApi()
            .On("PUT", Path + "/authenticate", """{"domain_name":"example.test","message":"Domain has been authenticated successfully."}""")
            .On("GET", Path, Config.Replace("\"authenticated\":false", "\"authenticated\":true", StringComparison.Ordinal));

        var status = await Setup(api).VerifyAsync("example.test");

        Assert.Equal(DomainState.Verified, status.State);
        Assert.Equal(["PUT " + Path + "/authenticate", "GET " + Path], api.Calls);
    }

    [Fact]
    public async Task Records_that_do_not_match_yet_are_not_an_error_when_checking()
    {
        var api = new DomainApi()
            .On("PUT", Path + "/authenticate", """{"code":"invalid_parameter","message":"value mismatch between DKIM records and the Brevo code"}""", HttpStatusCode.BadRequest)
            .On("GET", Path, Config);

        Assert.Equal(DomainState.Pending, (await Setup(api).VerifyAsync("example.test")).State);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "refused the key")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500: unauthorized_request: key [removed] is wrong")]
    public async Task Errors_become_a_failed_state_without_the_key(HttpStatusCode code, string expected)
    {
        var api = new DomainApi().On("GET", Path, $$"""{"code":"unauthorized_request","message":"key {{Key}} is wrong"}""", code);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.Failed, status.State);
        Assert.Contains(expected, status.Detail);
        Assert.DoesNotContain(Key, status.Detail);
    }

    [Fact]
    public async Task An_unreadable_answer_a_network_error_and_a_timeout_fail_and_cancellation_propagates()
    {
        var unreadable = new DomainApi().On("GET", Path, "{\"verified\":true}");
        var network = new DomainApi().On("GET", Path, () => throw new HttpRequestException("down"));
        var slow = new DomainApi().On("GET", Path, () => throw new TaskCanceledException());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Assert.Contains("could not read", (await Setup(unreadable).GetAsync("example.test")).Detail);
        Assert.Contains("network", (await Setup(network).GetAsync("example.test")).Detail);
        Assert.Contains("in time", (await Setup(slow).GetAsync("example.test")).Detail);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Setup(slow).GetAsync("example.test", cts.Token));
    }

    [Fact]
    public void The_adapter_sets_up_domains_with_its_api_key_only_when_one_is_stored()
    {
        var adapter = new BrevoAdapter(() => new HttpClient());

        Assert.True(adapter.CanSetUpDomains);
        Assert.Null(adapter.CreateDomainSetup(new Dictionary<string, string>()));
    }
}
