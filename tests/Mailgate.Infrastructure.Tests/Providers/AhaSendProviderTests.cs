using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.AhaSend;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>AHS-001 to AHS-012 (docs/specs/ahasend.md).</summary>
public class AhaSendProviderTests
{
    private const string ApiKey = "aha-sk-not-a-real-ahasend-key-for-tests";
    private const string Account = "6f1c2d3e-0000-4000-8000-000000000001";
    private const string Sender = "no-reply@mail.example.test";
    private const string Queued = """{"object":"list","data":[{"object":"message","id":"8a3c1a8e-1111-4222-8333-944455556666","message_id_header":"<x@mail.example.test>","recipient":{"email":"user@example.test"},"status":"queued","error":null}]}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static AhaSendProvider Build(FakeHttpHandler handler, string apiKey = ApiKey, string account = Account) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.ahasend.com/") }, new AhaSendOptions { ApiKey = apiKey, AccountId = account });

    private static (AhaSendProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.Accepted, string body = Queued)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { message });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_the_accounts_conversation_messages_with_a_bearer_key()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"https://api.ahasend.com/v2/accounts/{Account}/messages/conversation", request.RequestUri?.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Headers.Authorization?.ToString());
        var body = Body(handler);
        Assert.Equal(Sender, body.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal("Site A", body.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal("user@example.test", Assert.Single(body.GetProperty("to").EnumerateArray()).GetProperty("email").GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("html_content").GetString());
        Assert.Equal("Hi", body.GetProperty("text_content").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("reply_to").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null, fromName: "<>"));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("html_content", out _));
        Assert.False(body.TryGetProperty("reply_to", out _));
        Assert.False(body.GetProperty("from").TryGetProperty("name", out _));
        Assert.Equal("Hi", body.GetProperty("text_content").GetString());
    }

    [Fact]
    public async Task The_display_name_is_reduced_to_safe_characters()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: "Evil\" <x@evil.test>, Other"));

        Assert.Equal("Evil xevil.test Other", Body(handler).GetProperty("from").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_queued_message_is_sent_with_its_id()
    {
        var (provider, _) = Create();

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal("8a3c1a8e-1111-4222-8333-944455556666", result.ProviderMessageId);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Created)]
    public async Task Any_success_status_is_sent(HttpStatusCode status)
    {
        var (provider, _) = Create(status);

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_recipient_refused_inside_a_success_answer_is_a_permanent_failure_with_its_error()
    {
        var body = """{"object":"list","data":[{"object":"message","id":null,"recipient":{"email":"user@example.test"},"status":"error","error":"recipient user@example.test is suppressed"}]}""";
        var (provider, _) = Create(HttpStatusCode.Accepted, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("suppressed", result.Detail);
        Assert.DoesNotContain("user@example.test", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "anything")]
    [InlineData(HttpStatusCode.TooManyRequests, "Monthly quota reached")]
    [InlineData(HttpStatusCode.Forbidden, "Sending limit exceeded for this account")]
    public async Task A_used_up_quota_is_reported_as_quota_exhausted(HttpStatusCode status, string message)
    {
        var (provider, _) = Create(status, Error(message));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task The_request_rate_limit_is_a_temporary_failure()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("Too many requests, rate limited."));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Key_scope_and_account_problems_are_temporary(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("invalid credentials"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid request body")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "idempotency key reused")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "message too large")]
    public async Task Other_client_errors_are_permanent_failures_with_the_message(HttpStatusCode status, string message)
    {
        var (provider, _) = Create(status, Error(message));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(message, result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_conflicts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("try again"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_network_error_or_a_timeout_is_temporary_and_cancellation_propagates()
    {
        var network = Build(new FakeHttpHandler((_, _) => throw new HttpRequestException("reset")));
        Assert.Equal(SendOutcome.TransientFailure, (await network.SendAsync(Email())).Outcome);

        using var cts = new CancellationTokenSource();
        var cancelled = Build(new FakeHttpHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.SendAsync(Email(), cts.Token));
    }

    [Fact]
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_api_key()
    {
        var message = $"Bad address user@example.test or reply@example.test for 'Secret subject' key {ApiKey} body <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.BadRequest, Error(message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", Account, "AhaSend API key")]
    [InlineData(ApiKey, "", "AhaSend account ID")]
    [InlineData(ApiKey, "../other", "AhaSend account ID")]
    [InlineData(ApiKey, "a b", "AhaSend account ID")]
    public void Refuses_to_be_built_without_a_key_or_a_plain_account_id(string apiKey, string account, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey, account));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = "support@own-domain.test" });

        Assert.Equal("support@own-domain.test", Body(handler).GetProperty("from").GetProperty("email").GetString());
    }

    [Fact]
    public async Task A_message_without_a_from_address_fails_permanently_without_calling_the_provider()
    {
        var handler = new FakeHttpHandler((_, _) => throw new InvalidOperationException("The provider must not be called."));

        var result = await Build(handler).SendAsync(Email() with { FromAddress = null });

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("no From address", result.Detail);
        Assert.Empty(handler.Requests);
    }

    private static OutgoingEmail Many() => Email() with
    {
        Others = [new Recipient("two@example.test", RecipientKind.To), new Recipient("copy@example.test", RecipientKind.Cc), new Recipient("hidden@example.test", RecipientKind.Bcc)],
        Attachments = [new EmailAttachment("report.pdf", "application/pdf", "%PDF"u8.ToArray())],
    };

    private static string[] Emails(JsonElement list, string field = "email") =>
        [.. list.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString()! : a.GetProperty(field).GetString()!)];

    // AHS-016
    [Fact]
    public async Task Sends_to_cc_bcc_and_files_in_ahasends_conversation_fields()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Many());

        var body = Body(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Emails(body.GetProperty("to")));
        Assert.Equal(["copy@example.test"], Emails(body.GetProperty("cc")));
        Assert.Equal(["hidden@example.test"], Emails(body.GetProperty("bcc")));
        var file = Assert.Single(body.GetProperty("attachments").EnumerateArray());
        Assert.Equal("report.pdf", file.GetProperty("file_name").GetString());
        Assert.Equal("application/pdf", file.GetProperty("content_type").GetString());
        Assert.True(file.GetProperty("base64").GetBoolean());
        Assert.Equal(Convert.ToBase64String("%PDF"u8.ToArray()), file.GetProperty("data").GetString());
    }

    // AHS-017
    [Fact]
    public async Task Keeps_each_recipients_id_and_is_refused_only_when_every_copy_is()
    {
        var (provider, _) = Create(body: """
            {"object":"list","data":[
              {"object":"message","id":"a1","recipient":{"email":"user@example.test"},"status":"queued","error":null},
              {"object":"message","id":"a2","recipient":{"email":"Two@example.test"},"status":"queued","error":null},
              {"object":"message","id":null,"recipient":{"email":"copy@example.test"},"status":"error","error":"bad"}]}
            """);

        var result = await provider.SendAsync(Many());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal("a1", result.ProviderMessageId);
        Assert.Equal(["two@example.test=a2", "user@example.test=a1"], result.RecipientIds!.Select(p => $"{p.Key}={p.Value}").Order());

        var (refused, _) = Create(body: """
            {"object":"list","data":[{"object":"message","id":null,"recipient":{"email":"user@example.test"},"status":"error","error":"bad"},
              {"object":"message","id":null,"recipient":{"email":"two@example.test"},"status":"error","error":"bad"}]}
            """);
        Assert.Equal(SendOutcome.PermanentFailure, (await refused.SendAsync(Many())).Outcome);
    }
}
