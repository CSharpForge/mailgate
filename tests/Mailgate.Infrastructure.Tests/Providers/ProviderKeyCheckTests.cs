using System.Net;
using System.Text;
using Mailgate.Core.Providers;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>
/// PRV-021 and BRV-015, MLJ-013, RSD-015, AHS-015, MLR-014, SPL-013, EIT-014: each adapter checks its keys with one read-only request,
/// through a fake HTTP handler. Nothing is sent and no message contains a key.
/// </summary>
public class ProviderKeyCheckTests
{
    private const string Key = "not-a-real-key-for-checks";
    private const string DomainKey = "not-a-real-domain-key";
    private const string Account = "0a1b2c3d-0000-4000-8000-000000000001";

    private static Dictionary<string, string> Values(params (string Key, string Value)[] values) => values.ToDictionary(v => v.Key, v => v.Value);

    private static void NoKeyIn(KeyCheck check) => Assert.DoesNotContain(Key, check.Message ?? string.Empty);

    [Fact]
    public async Task Brevo_reads_the_account_and_a_401_refuses_the_api_key()
    {
        var works = new DomainApi().On("GET", "/v3/account", """{"email":"owner@example.test"}""");
        var refused = new DomainApi().On("GET", "/v3/account", """{"code":"unauthorized","message":"Key not found"}""", HttpStatusCode.Unauthorized);

        Assert.Equal(KeyCheckOutcome.Works, (await new BrevoAdapter(works.Http).CheckKeysAsync(Values(("ApiKey", Key)))).Outcome);
        Assert.Equal(Key, works.Handler.Requests[0].Headers.GetValues("api-key").Single());
        var check = await new BrevoAdapter(refused.Http).CheckKeysAsync(Values(("ApiKey", Key)));
        Assert.Equal((KeyCheckOutcome.Refused, "ApiKey"), (check.Outcome, check.Field));
        NoKeyIn(check);
        Assert.Equal(HttpMethod.Get, works.Handler.Requests.Single().Method);
    }

    [Fact]
    public async Task Mailjet_reads_one_sender_with_basic_authentication()
    {
        var api = new DomainApi().On("GET", "/v3/REST/sender?Limit=1", """{"Count":0,"Data":[],"Total":0}""");
        var refused = new DomainApi().On("GET", "/v3/REST/sender?Limit=1", "", HttpStatusCode.Unauthorized);
        var values = Values(("ApiKey", Key), ("SecretKey", "secret"));

        Assert.Equal(KeyCheckOutcome.Works, (await new MailjetAdapter(api.Http).CheckKeysAsync(values)).Outcome);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":secret")), api.Handler.Requests[0].Headers.Authorization!.ToString());
        Assert.Equal("ApiKey", (await new MailjetAdapter(refused.Http).CheckKeysAsync(values)).Field);
    }

    [Fact]
    public async Task Resend_accepts_a_sending_only_key_but_not_as_the_domain_setup_key()
    {
        const string Restricted = """{"statusCode":401,"name":"restricted_api_key","message":"This API key is restricted to only send emails."}""";
        var sendingOnly = new DomainApi().On("GET", "/domains?limit=1", Restricted, HttpStatusCode.Unauthorized);
        var both = new DomainApi().On("GET", "/domains?limit=1", Restricted, HttpStatusCode.Unauthorized);

        Assert.Equal(KeyCheckOutcome.Works, (await new ResendAdapter(sendingOnly.Http).CheckKeysAsync(Values(("ApiKey", Key)))).Outcome);
        var check = await new ResendAdapter(both.Http).CheckKeysAsync(Values(("ApiKey", Key), (HttpProviderAdapter.DomainKeyField, DomainKey)));
        Assert.Equal((KeyCheckOutcome.Refused, HttpProviderAdapter.DomainKeyField), (check.Outcome, check.Field));
        Assert.Contains("Full access", check.Message);
    }

    [Fact]
    public async Task Resend_refuses_an_unknown_key()
    {
        var api = new DomainApi().On("GET", "/domains?limit=1", """{"statusCode":400,"name":"validation_error","message":"API key is invalid"}""", HttpStatusCode.BadRequest);

        var check = await new ResendAdapter(api.Http).CheckKeysAsync(Values(("ApiKey", Key)));

        Assert.Equal((KeyCheckOutcome.Refused, "ApiKey"), (check.Outcome, check.Field));
        Assert.Equal("Bearer " + Key, api.Handler.Requests[0].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task AhaSend_pings_with_the_api_key_and_reads_domains_with_the_domain_setup_key()
    {
        var works = new DomainApi()
            .On("GET", "/v2/ping", """{"message":"pong"}""")
            .On("GET", $"/v2/accounts/{Account}/domains?limit=1", """{"object":"list","data":[]}""");
        var noScope = new DomainApi()
            .On("GET", "/v2/ping", """{"message":"pong"}""")
            .On("GET", $"/v2/accounts/{Account}/domains?limit=1", """{"message":"insufficient permissions"}""", HttpStatusCode.Forbidden);
        var values = Values(("AccountId", Account), ("ApiKey", Key), (HttpProviderAdapter.DomainKeyField, DomainKey));

        Assert.Equal(KeyCheckOutcome.Works, (await new AhaSendAdapter(works.Http).CheckKeysAsync(values)).Outcome);
        var check = await new AhaSendAdapter(noScope.Http).CheckKeysAsync(values);
        Assert.Equal((KeyCheckOutcome.Refused, HttpProviderAdapter.DomainKeyField), (check.Outcome, check.Field));
        Assert.Contains("domains:read", check.Message);
    }

    [Fact]
    public async Task AhaSend_refuses_an_invalid_api_key()
    {
        var api = new DomainApi().On("GET", "/v2/ping", """{"message":"invalid API key"}""", HttpStatusCode.Unauthorized);

        var check = await new AhaSendAdapter(api.Http).CheckKeysAsync(Values(("AccountId", Account), ("ApiKey", Key)));

        Assert.Equal((KeyCheckOutcome.Refused, "ApiKey"), (check.Outcome, check.Field));
    }

    [Fact]
    public async Task Maileroo_checks_only_the_domain_setup_key_and_says_the_sending_key_cannot_be_checked()
    {
        var api = new DomainApi().On("GET", "/v1/domains?page=1", """{"data":{"domains":[],"total_pages":1}}""");
        var noScope = new DomainApi().On("GET", "/v1/domains?page=1", """{"error":{"message":"Your API key does not have the required scope."}}""", HttpStatusCode.Forbidden);
        var values = Values(("ApiKey", Key), (HttpProviderAdapter.DomainKeyField, DomainKey));

        Assert.Equal(KeyCheckOutcome.Unsupported, (await new MailerooAdapter(api.Http).CheckKeysAsync(values)).Outcome);
        Assert.Equal("Bearer " + DomainKey, api.Handler.Requests.Single().Headers.Authorization!.ToString());
        Assert.Equal(HttpProviderAdapter.DomainKeyField, (await new MailerooAdapter(noScope.Http).CheckKeysAsync(values)).Field);
        Assert.Equal(KeyCheckOutcome.Unsupported, (await new MailerooAdapter(new DomainApi().Http).CheckKeysAsync(Values(("ApiKey", Key)))).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task An_unclear_answer_is_unreachable_not_refused(HttpStatusCode status)
    {
        var api = new DomainApi().On("GET", "/v3/account", "{}", status);

        var check = await new BrevoAdapter(api.Http).CheckKeysAsync(Values(("ApiKey", Key)));

        Assert.Equal(KeyCheckOutcome.Unreachable, check.Outcome);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), check.Message);
    }

    [Fact]
    public async Task A_network_error_or_timeout_is_unreachable_and_cancellation_propagates()
    {
        var down = new DomainApi().On("GET", "/v3/account", () => throw new HttpRequestException("down"));
        var slow = new DomainApi().On("GET", "/v3/account", () => throw new TaskCanceledException());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Assert.Contains("network", (await new BrevoAdapter(down.Http).CheckKeysAsync(Values(("ApiKey", Key)))).Message);
        Assert.Contains("in time", (await new BrevoAdapter(slow.Http).CheckKeysAsync(Values(("ApiKey", Key)))).Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new BrevoAdapter(slow.Http).CheckKeysAsync(Values(("ApiKey", Key)), cts.Token));
    }

    // EIT-014
    [Fact]
    public async Task Emailit_accepts_a_sending_scope_key_but_not_as_the_domain_setup_key()
    {
        const string Denied = """{"statusCode":403,"error":"Forbidden","message":"Permission denied: full"}""";
        var sendingOnly = new DomainApi().On("GET", "/v2/domains?limit=1", Denied, HttpStatusCode.Forbidden);
        var both = new DomainApi().On("GET", "/v2/domains?limit=1", Denied, HttpStatusCode.Forbidden);
        var full = new DomainApi().On("GET", "/v2/domains?limit=1", """{"data":[],"next_page_url":null}""");

        Assert.Equal(KeyCheckOutcome.Works, (await new EmailitAdapter(sendingOnly.Http).CheckKeysAsync(Values(("ApiKey", Key)))).Outcome);
        Assert.Equal("Bearer " + Key, sendingOnly.Handler.Requests.Single().Headers.Authorization!.ToString());
        Assert.Equal(KeyCheckOutcome.Works, (await new EmailitAdapter(full.Http).CheckKeysAsync(Values(("ApiKey", Key), (HttpProviderAdapter.DomainKeyField, DomainKey)))).Outcome);
        var check = await new EmailitAdapter(both.Http).CheckKeysAsync(Values(("ApiKey", Key), (HttpProviderAdapter.DomainKeyField, DomainKey)));
        Assert.Equal((KeyCheckOutcome.Refused, HttpProviderAdapter.DomainKeyField), (check.Outcome, check.Field));
        Assert.Contains("Full Access", check.Message);
        Assert.Equal(HttpMethod.Get, both.Handler.Requests[0].Method);
    }

    // EIT-014
    [Fact]
    public async Task Emailit_refuses_an_invalid_key()
    {
        var api = new DomainApi().On("GET", "/v2/domains?limit=1", """{"statusCode":401,"error":"Unauthorized","message":"Invalid API key"}""", HttpStatusCode.Unauthorized);

        var check = await new EmailitAdapter(api.Http).CheckKeysAsync(Values(("ApiKey", Key)));

        Assert.Equal((KeyCheckOutcome.Refused, "ApiKey"), (check.Outcome, check.Field));
        NoKeyIn(check);
    }

    // SPL-013
    [Fact]
    public async Task SendPulse_reads_its_senders_with_a_bearer_key_and_401_or_403_refuse_it()
    {
        var works = new DomainApi().On("GET", "/smtp/senders", """["website@mail.example.test"]""");
        var refused = new DomainApi().On("GET", "/smtp/senders", "", HttpStatusCode.Unauthorized);
        var forbidden = new DomainApi().On("GET", "/smtp/senders", """{"message":"Account expired","error_code":403}""", HttpStatusCode.Forbidden);
        var values = Values(("ApiKey", Key));

        Assert.Equal(KeyCheckOutcome.Works, (await new SendPulseAdapter(works.Http).CheckKeysAsync(values)).Outcome);
        Assert.Equal("Bearer " + Key, works.Handler.Requests[0].Headers.Authorization!.ToString());
        Assert.Equal(HttpMethod.Get, works.Handler.Requests.Single().Method);
        foreach (var api in new[] { refused, forbidden })
        {
            var check = await new SendPulseAdapter(api.Http).CheckKeysAsync(values);
            Assert.Equal((KeyCheckOutcome.Refused, "ApiKey"), (check.Outcome, check.Field));
            NoKeyIn(check);
        }
    }
}
