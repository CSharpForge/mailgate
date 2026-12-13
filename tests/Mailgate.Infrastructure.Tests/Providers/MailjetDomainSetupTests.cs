using System.Net;
using System.Text;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>MLJ-011, MLJ-012: Mailjet's sender and DNS API, through a fake HTTP handler.</summary>
public class MailjetDomainSetupTests
{
    private const string Key = "not-a-real-mailjet-key";
    private const string Secret = "not-a-real-mailjet-secret";
    private const string Senders = "/v3/REST/sender?Email=%2A%40example.test";

    private const string Inactive = """{"Count":1,"Data":[{"ID":8000,"Email":"*@example.test","Status":"Inactive","DNSID":-1}],"Total":1}""";
    private const string Dns = """
        {"Count":2,"Data":[
          {"ID":11,"Domain":"other.test","DKIMStatus":"OK"},
          {"ID":12,"Domain":"example.test","DKIMRecordName":"mailjet._domainkey.example.test","DKIMRecordValue":"k=rsa; p=MIGf","DKIMStatus":"Not checked",
           "SPFRecordValue":"v=spf1 include:spf.mailjet.com ~all","SPFStatus":"Not checked","OwnerShipToken":"abc123","OwnerShipTokenRecordName":"mailjet._abc123.example.test"}],"Total":2}
        """;

    private static IDomainSetup Setup(DomainApi api) =>
        new MailjetAdapter(api.Http).CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = Key, ["SecretKey"] = Secret })!;

    [Fact]
    public async Task A_domain_without_a_live_domain_sender_is_not_added()
    {
        var api = new DomainApi().On("GET", Senders, """{"Count":1,"Data":[{"ID":1,"Email":"*@example.test","Status":"Deleted"}],"Total":1}""");

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.NotAdded, status.State);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":" + Secret)), api.Handler.Requests[0].Headers.Authorization!.ToString());
        Assert.StartsWith("https://api.mailjet.com/v3/REST/sender", api.Handler.Requests[0].RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adding_creates_the_domain_sender_and_reads_its_dns_records()
    {
        var api = new DomainApi()
            .On("POST", "/v3/REST/sender", Inactive, HttpStatusCode.Created)
            .On("GET", Senders, Inactive)
            .On("GET", "/v3/REST/dns?Limit=1000", Dns);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal("""{"Email":"*@example.test","EmailType":"transactional"}""", api.BodyOf("POST", "/v3/REST/sender"));
        Assert.Equal(DomainState.Pending, status.State);
        Assert.Equal(
            [
                ("TXT", "mailjet._abc123.example.test", "abc123", "Ownership"),
                ("TXT", "mailjet._domainkey.example.test", "k=rsa; p=MIGf", "DKIM"),
                ("TXT", "@", "v=spf1 include:spf.mailjet.com ~all", "SPF"),
            ],
            DomainApi.Records(status));
    }

    [Fact]
    public async Task A_sender_whose_dns_entry_is_not_there_yet_is_pending_without_records()
    {
        var api = new DomainApi().On("GET", Senders, Inactive).On("GET", "/v3/REST/dns?Limit=1000", """{"Count":0,"Data":[],"Total":0}""");

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.Pending, status.State);
        Assert.Empty(status.Records);
        Assert.NotNull(status.Detail);
    }

    [Fact]
    public async Task Checking_runs_the_dns_check_and_validation_and_an_active_sender_with_dkim_ok_is_verified()
    {
        var api = new DomainApi()
            .On("GET", Senders, Inactive)
            .On("GET", Senders, Inactive.Replace("Inactive", "Active", StringComparison.Ordinal))
            .On("GET", "/v3/REST/dns?Limit=1000", Dns)
            .On("GET", "/v3/REST/dns?Limit=1000", Dns.Replace("\"DKIMStatus\":\"Not checked\"", "\"DKIMStatus\":\"OK\"", StringComparison.Ordinal))
            .On("POST", "/v3/REST/dns/12/check", """{"Count":1,"Data":[{"DKIMStatus":"OK","SPFStatus":"OK"}],"Total":1}""", HttpStatusCode.Created)
            .On("POST", "/v3/REST/sender/8000/validate", """{"Count":1,"Data":[{"ValidationMethod":"ActivationEmail"}],"Total":1}""", HttpStatusCode.Created);

        var status = await Setup(api).VerifyAsync("example.test");

        Assert.Contains("POST /v3/REST/dns/12/check", api.Calls);
        Assert.Contains("POST /v3/REST/sender/8000/validate", api.Calls);
        Assert.Equal(DomainState.Verified, status.State);
    }

    [Fact]
    public async Task A_refused_key_fails_without_the_keys()
    {
        var api = new DomainApi().On("GET", Senders, $$"""{"ErrorMessage":"Bad key {{Key}}","StatusCode":401}""", HttpStatusCode.Unauthorized);

        var status = await Setup(api).GetAsync("example.test");

        Assert.Equal(DomainState.Failed, status.State);
        Assert.Contains("refused the key", status.Detail);
    }

    [Fact]
    public async Task Another_error_names_mailjets_message_without_the_keys()
    {
        var api = new DomainApi().On("POST", "/v3/REST/sender", $$"""{"ErrorMessage":"Invalid {{Secret}} value","StatusCode":400}""", HttpStatusCode.BadRequest);

        var status = await Setup(api).AddAsync("example.test");

        Assert.Equal(DomainState.Failed, status.State);
        Assert.Contains("Invalid [removed] value", status.Detail);
        Assert.DoesNotContain(Secret, status.Detail);
    }

    [Fact]
    public void The_adapter_needs_both_keys()
    {
        var adapter = new MailjetAdapter(() => new HttpClient());

        Assert.True(adapter.CanSetUpDomains);
        Assert.Null(adapter.CreateDomainSetup(new Dictionary<string, string> { ["ApiKey"] = Key }));
    }
}
