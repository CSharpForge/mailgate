using System.Net;
using System.Text;
using MailKit.Security;
using Mailgate.Core.Providers;
using Mailgate.Infrastructure.Providers;
using Mailgate.Infrastructure.Providers.Smtp;
using MimeKit;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>
/// PRV-021 and BRV-015, MLJ-013, RSD-015, PMK-014, AHS-015, MLR-014, SMT-013: each adapter checks its keys with one read-only request,
/// through a fake HTTP handler (or a fake SMTP session). Nothing is sent and no message contains a key.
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
    public async Task Postmark_reads_the_server_and_the_servers_with_the_account_token()
    {
        var api = new DomainApi()
            .On("GET", "/server", """{"ID":1,"Name":"My First Server"}""")
            .On("GET", "/servers?count=1&offset=0", """{"ErrorCode":10,"Message":"Bad or missing API token"}""", HttpStatusCode.Unauthorized);

        var check = await new PostmarkAdapter(api.Http).CheckKeysAsync(Values(("ServerToken", Key), (HttpProviderAdapter.DomainKeyField, DomainKey)));

        Assert.Equal((KeyCheckOutcome.Refused, HttpProviderAdapter.DomainKeyField), (check.Outcome, check.Field));
        Assert.Equal(Key, api.Request("GET", "/server").Headers.GetValues("X-Postmark-Server-Token").Single());
        Assert.Equal(DomainKey, api.Request("GET", "/servers?count=1&offset=0").Headers.GetValues("X-Postmark-Account-Token").Single());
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

    [Fact]
    public async Task Sweego_has_no_check()
    {
        var api = new DomainApi();

        Assert.Equal(KeyCheckOutcome.Unsupported, (await new SweegoAdapter(api.Http).CheckKeysAsync(Values(("ApiKey", Key)))).Outcome);
        Assert.Empty(api.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task An_unclear_answer_is_unreachable_not_refused(HttpStatusCode status)
    {
        var api = new DomainApi().On("GET", "/server", "{}", status);

        var check = await new PostmarkAdapter(api.Http).CheckKeysAsync(Values(("ServerToken", Key)));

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

    private static Dictionary<string, string> Smtp() => new()
    {
        ["Host"] = "smtp.example.test", ["Port"] = "587", ["Security"] = SmtpAdapter.StartTls, ["UserName"] = "user@example.test", ["Password"] = Key,
    };

    [Fact]
    public async Task Smtp_signs_in_and_disconnects_without_sending()
    {
        var session = new CheckSession();

        var check = await new SmtpAdapter(() => session).CheckKeysAsync(Smtp());

        Assert.Equal(KeyCheckOutcome.Works, check.Outcome);
        Assert.Equal(["connect smtp.example.test:587", "auth user@example.test", "quit"], session.Calls);
    }

    [Fact]
    public async Task Smtp_refuses_a_rejected_sign_in_and_calls_a_connection_failure_unreachable()
    {
        var refused = await new SmtpAdapter(() => new CheckSession { Fail = new AuthenticationException("535 bad password " + Key) }).CheckKeysAsync(Smtp());
        var down = await new SmtpAdapter(() => new CheckSession { Fail = new IOException("connection reset") }).CheckKeysAsync(Smtp());

        Assert.Equal((KeyCheckOutcome.Refused, "Password"), (refused.Outcome, refused.Field));
        NoKeyIn(refused);
        Assert.Equal(KeyCheckOutcome.Unreachable, down.Outcome);
    }

    /// <summary>An SMTP session that records the conversation and can fail at sign-in. It refuses to send.</summary>
    private sealed class CheckSession : ISmtpSession
    {
        public Exception? Fail { get; init; }

        public List<string> Calls { get; } = [];

        public Task ConnectAsync(string host, int port, SmtpSecurity security, CancellationToken ct)
        {
            Calls.Add($"connect {host}:{port}");
            return Task.CompletedTask;
        }

        public Task AuthenticateAsync(string userName, string password, CancellationToken ct)
        {
            Calls.Add("auth " + userName);
            return Fail is null ? Task.CompletedTask : Task.FromException(Fail);
        }

        public Task SendAsync(MimeMessage message, CancellationToken ct) => throw new InvalidOperationException("A key check must not send.");

        public Task DisconnectAsync(CancellationToken ct)
        {
            Calls.Add("quit");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
