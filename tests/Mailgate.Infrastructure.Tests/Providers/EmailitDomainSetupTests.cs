using System.Net;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>EIT-012, EIT-013: Emailit's domains API with the domain setup key, through a fake HTTP handler.</summary>
public class EmailitDomainSetupTests
{
    private const string SendKey = "em_not_a_real_sending_key";
    private const string FullKey = "em_not_a_real_full_access_key";
    private const string Path = "/v2/domains/example.test";

    private const string Domain = """
        {"object":"domain","id":"dom_4K468YrjOkR1wwdhqiO0G9XEUey","name":"example.test","verification_status":"pending","denial_reason":null,"dns_records":[
          {"required":true,"type":"MX","name":"emailit.example.test","value":"feedback.emailit.com","priority":10,"ttl":"auto","status":"pending","error":null},
          {"required":true,"type":"TXT","name":"emailit.example.test","value":"v=spf1 include:_spf.emailit.com ~all","priority":null,"ttl":"auto","status":"pending","error":null},
          {"required":true,"type":"TXT","name":"emailit._domainkey.example.test","value":"v=DKIM1; k=rsa; p=MIGf","priority":null,"ttl":"auto","status":"pending","error":null},
          {"required":false,"type":"TXT","name":"_dmarc.example.test","value":"v=DMARC1; p=none","priority":null,"ttl":"auto","status":"missing","error":null},
          {"required":false,"type":"CNAME","name":"go.example.test","value":"track.emailit.com","priority":null,"ttl":"auto","status":"missing","error":null}]}
        """;

    private static IDomainSetup Setup(DomainApi api) =>
        new EmailitAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = SendKey, [HttpProviderAdapter.DomainKeyField] = FullKey })!;

    [Fact]
    public void Without_the_domain_setup_key_there_is_no_domain_setup()
    {
        var adapter = new EmailitAdapter(() => new HttpClient());

        Assert.True(adapter.CanSetUpDomains);
        Assert.Null(adapter.CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = SendKey }));
        Assert.Contains(adapter.Fields, f => f.Key == HttpProviderAdapter.DomainKeyField && f.Secret && f.Optional);
    }

    [Fact]
    public async Task A_domain_emailit_does_not_have_is_not_added_and_the_full_access_key_is_used()
    {
        var api = new DomainApi().On("GET", Path, """{"error":"Domain not found"}""", HttpStatusCode.NotFound);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal("Bearer " + FullKey, api.Handler.Requests[0].Headers.Authorization!.ToString());
        Assert.Equal("https://api.emailit.com/v2/domains/example.test", api.Handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task Adding_posts_the_name_and_reads_only_the_required_records()
    {
        var api = new DomainApi().On("POST", "/v2/domains", Domain, HttpStatusCode.Created);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"name":"example.test"}""", api.BodyOf("POST", "/v2/domains"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [
                ("MX", "emailit.example.test", "feedback.emailit.com", "Return path"),
                ("TXT", "emailit.example.test", "v=spf1 include:_spf.emailit.com ~all", "SPF"),
                ("TXT", "emailit._domainkey.example.test", "v=DKIM1; k=rsa; p=MIGf", "DKIM"),
            ],
            DomainApi.Records(status));
        Assert.Equal(10, status.Records[0].Record.Priority);
        Assert.Null(status.Records[1].Record.Priority);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, """{"error":"Conflict","message":"Domain already exists"}""")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"error":"Unprocessable Entity","message":"The domain has already been taken."}""")]
    public async Task Adding_a_domain_emailit_has_already_reads_it(HttpStatusCode code, string answer)
    {
        var api = new DomainApi().On("POST", "/v2/domains", answer, code).On("GET", Path, Domain);

        Assert.Equal(DomainState.Pending, (await Setup(api).AddAsync("example.test")).State);
    }

    [Fact]
    public async Task Checking_asks_emailit_to_verify_and_a_verified_domain_is_verified()
    {
        var api = new DomainApi().On("POST", Path + "/verify", Domain.Replace("\"verification_status\":\"pending\"", "\"verification_status\":\"verified\"", StringComparison.Ordinal));

        var status = await Setup(api).VerifyAsync("example.test");

        Assert.Equal(DomainState.Verified, status.State);
        Assert.Equal(3, status.Records.Count);
    }

    [Fact]
    public async Task Checking_a_domain_emailit_does_not_have_says_it_is_not_added()
    {
        var api = new DomainApi().On("POST", Path + "/verify", """{"error":"Domain not found"}""", HttpStatusCode.NotFound);

        Assert.Equal(DomainState.NotAdded, (await Setup(api).VerifyAsync("example.test")).State);
    }

    [Fact]
    public async Task A_domain_under_review_waits_and_a_denied_one_fails_with_the_reason()
    {
        var review = new DomainApi().On("GET", Path, Domain.Replace("\"verification_status\":\"pending\"", "\"verification_status\":\"pending_review\"", StringComparison.Ordinal));
        var denied = new DomainApi().On("GET", Path, Domain
            .Replace("\"verification_status\":\"pending\"", "\"verification_status\":\"denied\"", StringComparison.Ordinal)
            .Replace("\"denial_reason\":null", $"\"denial_reason\":\"Looks like spam {FullKey}\"", StringComparison.Ordinal));

        Assert.Equal(DomainState.Pending, (await Setup(review).GetAsync("example.test")).State);
        var status = await Setup(denied).GetAsync("example.test");
        Assert.Equal(DomainState.Failed, status.State);
        Assert.Contains("denied", status.Detail);
        Assert.Contains("Looks like spam", status.Detail);
        Assert.DoesNotContain(FullKey, status.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "refused the key")]
    [InlineData(HttpStatusCode.Forbidden, "refused the key")]
    [InlineData(HttpStatusCode.BadRequest, "HTTP 400: bad [removed]")]
    public async Task Errors_fail_without_the_key(HttpStatusCode code, string expected)
    {
        var api = new DomainApi().On("GET", Path, $$"""{"error":"Bad Request","message":"bad {{FullKey}}"}""", code);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.Failed, status.State);
        Assert.Contains(expected, status.Detail);
        Assert.DoesNotContain(FullKey, status.Detail);
    }

    [Fact]
    public async Task Without_a_message_the_error_name_is_given()
    {
        var api = new DomainApi().On("GET", Path, """{"error":"Domain limit reached"}""", HttpStatusCode.UnprocessableEntity);

        Assert.Contains("Domain limit reached", (await Setup(api).GetAsync("example.test")).Detail);
    }

    [Fact]
    public async Task A_network_error_fails_and_cancellation_propagates()
    {
        var down = new DomainApi().On("GET", Path, () => throw new HttpRequestException("down"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Assert.Contains("network", (await Setup(down).GetAsync("example.test")).Detail);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Setup(new DomainApi().On("GET", Path, () => throw new TaskCanceledException())).GetAsync("example.test", cts.Token));
    }
}
