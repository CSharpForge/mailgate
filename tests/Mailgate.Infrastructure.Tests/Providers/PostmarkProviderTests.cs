using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Postmark;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>PMK-001 to PMK-011 (docs/specs/postmark.md).</summary>
public class PostmarkProviderTests
{
    private const string Token = "not-a-real-postmark-server-token";
    private const string Sender = "no-reply@mail.example.test";
    private const string Accepted = """{"To":"user@example.test","SubmittedAt":"2026-12-13T10:00:00Z","MessageID":"b7bc2f4a-e38e-4336-af7d-e6c392c2f817","ErrorCode":0,"Message":"OK"}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static PostmarkProvider Build(FakeHttpHandler handler, string token = Token) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.postmarkapp.com/") }, new PostmarkOptions { ServerToken = token });

    private static (PostmarkProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Accepted)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(int code, string message) => JsonSerializer.Serialize(new { ErrorCode = code, Message = message });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_postmark_with_the_server_token()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.postmarkapp.com/email", request.RequestUri?.ToString());
        Assert.Equal(Token, Assert.Single(request.Headers.GetValues("X-Postmark-Server-Token")));
        Assert.Contains("application/json", request.Headers.Accept.ToString());
        var body = Body(handler);
        Assert.Equal($"Site A <{Sender}>", body.GetProperty("From").GetString());
        Assert.Equal("user@example.test", body.GetProperty("To").GetString());
        Assert.Equal("Secret subject", body.GetProperty("Subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("HtmlBody").GetString());
        Assert.Equal("Hi", body.GetProperty("TextBody").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("ReplyTo").GetString());
        Assert.Equal("outbound", body.GetProperty("MessageStream").GetString());
        Assert.False(body.GetProperty("TrackOpens").GetBoolean());
        Assert.Equal("None", body.GetProperty("TrackLinks").GetString());
    }

    [Fact]
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("HtmlBody", out _));
        Assert.False(body.TryGetProperty("ReplyTo", out _));
    }

    [Theory]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other <no-reply@mail.example.test>")]
    [InlineData("<>\"", "no-reply@mail.example.test")]
    public async Task The_display_name_is_reduced_to_safe_characters(string name, string expected)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.Equal(expected, Body(handler).GetProperty("From").GetString());
    }

    [Fact]
    public async Task A_success_is_sent_with_the_message_id()
    {
        var (provider, _) = Create();

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal("b7bc2f4a-e38e-4336-af7d-e6c392c2f817", result.ProviderMessageId);
    }

    [Fact]
    public async Task An_inactive_recipient_is_a_permanent_failure()
    {
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Error(406, "You tried to send to recipient(s) that have been marked as inactive."));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("406", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 10, "No Account or Server API tokens were supplied")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 10, "Bad or missing API token")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 412, "While your account is pending approval, all recipients must share the From domain.")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 413, "This account is not approved to send email.")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 1235, "The message stream does not exist.")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 1480, "IP address not authorized.")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 400, "The 'From' address you supplied is not a Sender Signature on your account.")]
    public async Task Token_signature_approval_stream_and_ip_problems_are_temporary(HttpStatusCode status, int code, string message)
    {
        var (provider, _) = Create(status, Error(code, message));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, 405, "Not allowed to send: monthly limit reached")]
    [InlineData(HttpStatusCode.UnprocessableEntity, 999, "You have used up your monthly quota")]
    [InlineData(HttpStatusCode.PaymentRequired, 0, "anything")]
    public async Task A_used_up_monthly_allowance_is_reported_as_quota_exhausted(HttpStatusCode status, int code, string message)
    {
        var (provider, _) = Create(status, Error(code, message));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(300, "Invalid email request")]
    [InlineData(402, "Invalid JSON")]
    [InlineData(403, "Invalid request field(s): 'From'.")]
    public async Task Other_request_errors_are_permanent_failures_naming_the_code(int code, string message)
    {
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Error(code, message));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("ErrorCode " + code, result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task Rate_limits_and_server_errors_are_temporary(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error(0, "try later"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_network_error_is_temporary_and_cancellation_propagates()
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
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_token()
    {
        var message = $"Bad address user@example.test or reply@example.test for 'Secret subject' token {Token} body <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Error(300, message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", Token, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }
    }

    [Theory]
    [InlineData("", "Postmark server token")]
    public void Refuses_to_be_built_without_a_token(string token, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), token));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = "support@own-domain.test" });

        Assert.Equal("Site A <support@own-domain.test>", Body(handler).GetProperty("From").GetString());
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
}
