using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Smtp2go;

namespace Mailgate.Infrastructure.Tests.Providers;

public class Smtp2goProviderTests
{
    private const string ApiKey = "api-not-a-real-smtp2go-key-for-tests";
    private const string Sender = "no-reply@mail.example.test";
    private const string Success = """{"request_id":"aa253464","data":{"succeeded":1,"failed":0,"failures":[],"email_id":"1u0SwL-B9zBpi9ffUq-JAB2"}}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text);

    private static Smtp2goProvider Build(FakeHttpHandler handler, string apiKey = ApiKey, string sender = Sender) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.smtp2go.com/v3/") }, new Smtp2goOptions { ApiKey = apiKey, SenderAddress = sender });

    private static (Smtp2goProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Success)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string code, string message = "problem") =>
        JsonSerializer.Serialize(new { request_id = "r1", data = new { error_code = code, error = message } });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_smtp2go_with_the_key_in_a_header()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.smtp2go.com/v3/email/send", request.RequestUri?.ToString());
        Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("X-Smtp2go-Api-Key")));
        var body = Body(handler);
        Assert.False(body.TryGetProperty("api_key", out _));
        Assert.Equal($"Site A <{Sender}>", body.GetProperty("sender").GetString());
        Assert.Equal("user@example.test", Assert.Single(body.GetProperty("to").EnumerateArray()).GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("html_body").GetString());
        Assert.Equal("Hi", body.GetProperty("text_body").GetString());
        var header = Assert.Single(body.GetProperty("custom_headers").EnumerateArray());
        Assert.Equal("Reply-To", header.GetProperty("header").GetString());
        Assert.Equal("reply@example.test", header.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("html_body", out _));
        Assert.False(body.TryGetProperty("custom_headers", out _));
        Assert.Equal("Hi", body.GetProperty("text_body").GetString());
    }

    [Theory]
    [InlineData("Site A", "Site A <no-reply@mail.example.test>")]
    [InlineData("Bob's Café & Co.", "Bob's Café & Co. <no-reply@mail.example.test>")]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other <no-reply@mail.example.test>")]
    [InlineData("<>\"", "no-reply@mail.example.test")]
    [InlineData("   ", "no-reply@mail.example.test")]
    public async Task The_display_name_is_reduced_to_safe_characters(string name, string expectedSender)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.Equal(expectedSender, Body(handler).GetProperty("sender").GetString());
    }

    [Theory]
    [InlineData(Success)]
    [InlineData("""{"data":{"succeeded":1,"email_id":"x"}}""")]
    [InlineData("""{"data":{"email_id":"x"}}""")]
    [InlineData("")]
    public async Task A_success_without_failures_is_reported_as_sent(string body)
    {
        var (provider, _) = Create(HttpStatusCode.OK, body);

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData("""{"data":{"succeeded":0,"failed":1,"failures":["rejected"]}}""")]
    [InlineData("""{"data":{"succeeded":0,"failed":1}}""")]
    [InlineData("""{"data":{"succeeded":0,"failed":0,"failures":["rejected"]}}""")]
    public async Task A_200_that_reports_a_failure_is_a_temporary_failure(string body)
    {
        var (provider, _) = Create(HttpStatusCode.OK, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Null(result.ProviderMessageId);
    }

    [Fact]
    public async Task A_402_is_reported_as_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.PaymentRequired, Error("E_ApiResponseCodes.API_EXCEPTION"));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_429_is_a_temporary_failure_not_a_used_up_quota()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("E_ApiResponseCodes.API_EXCEPTION"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Key_and_permission_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("E_ApiResponseCodes.ENDPOINT_PERMISSION_DENIED"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Other_client_errors_are_permanent_failures_naming_the_error_code(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("E_ApiResponseCodes.NON_VALIDATING_IN_PAYLOAD"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("NON_VALIDATING_IN_PAYLOAD", result.Detail);
    }

    [Fact]
    public async Task The_error_code_is_also_read_from_the_top_level()
    {
        var (provider, _) = Create(HttpStatusCode.BadRequest, """{"error":"bad","error_code":"E_ApiResponseCodes.API_EXCEPTION"}""");

        Assert.Contains("API_EXCEPTION", (await provider.SendAsync(Email())).Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Timeouts_conflicts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("E_ApiResponseCodes.API_EXCEPTION"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_network_error_or_a_timeout_is_a_temporary_failure()
    {
        var network = Build(new FakeHttpHandler((_, _) => throw new HttpRequestException("reset")));
        var timeout = Build(new FakeHttpHandler((_, _) => throw new TaskCanceledException("timed out")));

        Assert.Equal(SendOutcome.TransientFailure, (await network.SendAsync(Email())).Outcome);
        Assert.Equal(SendOutcome.TransientFailure, (await timeout.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task Cancellation_requested_by_the_caller_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        var provider = Build(new FakeHttpHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SendAsync(Email(), cts.Token));
    }

    [Fact]
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_api_key()
    {
        var message = $"Bad address user@example.test or reply@example.test for 'Secret subject' key {ApiKey} body <p>Hi</p>";
        var failures = JsonSerializer.Serialize(new { data = new { succeeded = 0, failed = 1, failures = new[] { message } } });
        var rejected = Create(HttpStatusCode.BadRequest, Error("E_ApiResponseCodes.NON_VALIDATING_IN_PAYLOAD", message)).Provider;
        var failed = Create(HttpStatusCode.OK, failures).Provider;

        foreach (var result in new[] { await rejected.SendAsync(Email()), await failed.SendAsync(Email()) })
        {
            foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
            {
                Assert.DoesNotContain(secret, result.Detail);
            }

            Assert.True(result.Detail!.Length <= 300);
        }
    }

    [Theory]
    [InlineData("", Sender, "SMTP2GO API key")]
    [InlineData("  ", Sender, "SMTP2GO API key")]
    [InlineData(ApiKey, "", "From address")]
    [InlineData(ApiKey, "Name <a@example.test>", "From address")]
    public void Refuses_to_be_built_without_an_api_key_or_with_a_bad_sender_address(string apiKey, string sender, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey, sender));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task A_success_returns_the_email_id()
    {
        var (provider, _) = Create();

        Assert.Equal("1u0SwL-B9zBpi9ffUq-JAB2", (await provider.SendAsync(Email())).ProviderMessageId);
    }


    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = Own });

        Assert.Equal($"Site A <{Own}>", Body(handler).GetProperty("sender").GetString());
    }
}
