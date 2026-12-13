using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Sweego;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>SWG-001 to SWG-012 (docs/specs/sweego.md).</summary>
public class SweegoProviderTests
{
    private const string ApiKey = "not-a-real-sweego-key-for-tests";
    private const string Sender = "no-reply@mail.example.test";
    private const string Accepted = """{"channel":"email","provider":"sweego","swg_uids":{"user@example.test":"02-f55c5646-6e83-4393-a77d-511ef4c98585"},"transaction_id":"3fa85f64-5717-4562-b3fc-2c963f66afa6"}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static SweegoProvider Build(FakeHttpHandler handler, string apiKey = ApiKey) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.sweego.io/") }, new SweegoOptions { ApiKey = apiKey });

    private static (SweegoProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Accepted)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string detail) => JsonSerializer.Serialize(new { detail });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_sweego_with_the_api_key_header()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.sweego.io/send", request.RequestUri?.ToString());
        Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("Api-Key")));
        Assert.Null(request.Headers.Authorization);
        var body = Body(handler);
        Assert.Equal("email", body.GetProperty("channel").GetString());
        Assert.Equal("sweego", body.GetProperty("provider").GetString());
        var recipient = Assert.Single(body.GetProperty("recipients").EnumerateArray());
        Assert.Equal("user@example.test", recipient.GetProperty("email").GetString());
        Assert.Equal(Sender, body.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal("Site A", body.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("message-html").GetString());
        Assert.Equal("Hi", body.GetProperty("message-txt").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("reply-to").GetProperty("email").GetString());
        Assert.False(body.GetProperty("tracking_open").GetBoolean());
    }

    [Fact]
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("message-html", out _));
        Assert.False(body.TryGetProperty("reply-to", out _));
        Assert.Equal("Hi", body.GetProperty("message-txt").GetString());
    }

    [Theory]
    [InlineData("Site A", "Site A")]
    [InlineData("Bob's Café & Co.", "Bob's Café & Co.")]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other")]
    public async Task The_display_name_is_reduced_to_safe_characters(string name, string expected)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.Equal(expected, Body(handler).GetProperty("from").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("<>\"")]
    [InlineData("   ")]
    public async Task A_display_name_with_nothing_safe_left_is_left_out(string name)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.False(Body(handler).GetProperty("from").TryGetProperty("name", out _));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task Success_statuses_are_reported_as_sent(HttpStatusCode status)
    {
        var (provider, _) = Create(status);

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_success_returns_the_recipients_swg_uid()
    {
        var (provider, _) = Create();

        Assert.Equal("02-f55c5646-6e83-4393-a77d-511ef4c98585", (await provider.SendAsync(Email())).ProviderMessageId);
    }

    [Theory]
    [InlineData("""{"swg_uids":{"USER@Example.test":"02-aaa"},"transaction_id":"t-1"}""", "02-aaa")]
    [InlineData("""{"swg_uids":{"someone-else@example.test":"02-bbb"},"transaction_id":"t-1"}""", "02-bbb")]
    [InlineData("""{"swg_uids":["02-ccc"],"transaction_id":"t-1"}""", "02-ccc")]
    [InlineData("""{"swg_uids":{},"transaction_id":"t-1"}""", "t-1")]
    [InlineData("""{"transaction_id":"t-1"}""", "t-1")]
    [InlineData("not json", null)]
    public async Task The_message_id_falls_back_to_any_uid_then_the_transaction_id(string body, string? expected)
    {
        var (provider, _) = Create(HttpStatusCode.OK, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal(expected, result.ProviderMessageId);
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "anything")]
    [InlineData(HttpStatusCode.TooManyRequests, "Daily quota reached")]
    [InlineData(HttpStatusCode.Forbidden, "No credit left on this account")]
    [InlineData(HttpStatusCode.BadRequest, "Sending limit exceeded")]
    [InlineData(HttpStatusCode.Forbidden, "Daily limit reached")]
    public async Task A_used_up_quota_is_reported_as_quota_exhausted(HttpStatusCode status, string detail)
    {
        var (provider, _) = Create(status, Error(detail));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task Any_other_429_is_a_temporary_failure_not_a_used_up_quota()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("Too many requests"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Key_account_and_domain_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("Access forbidden / restricted account"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "malformed data")]
    [InlineData(HttpStatusCode.NotFound, "Resource not found")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "Request size exceeds maximum size allowed")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "Field 'channel' is missing")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "Field 'headers' limited to 5 headers")]
    public async Task Other_client_errors_are_permanent_failures_naming_the_status_and_detail(HttpStatusCode status, string detail)
    {
        var (provider, _) = Create(status, Error(detail));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("HTTP " + (int)status, result.Detail);
        Assert.Contains(detail, result.Detail);
    }

    [Fact]
    public async Task A_validation_error_list_is_read_for_its_messages()
    {
        var body = """{"detail":[{"loc":["body","recipients"],"msg":"field required","type":"value_error.missing"}]}""";
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("field required", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotImplemented)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_conflicts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("Unable to send message"));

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
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Error(message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", "Sweego API key")]
    [InlineData("  ", "Sweego API key")]
    public void Refuses_to_be_built_without_an_api_key(string apiKey, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey));

        Assert.Contains(setting, error.Message);
    }

    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = Own });

        Assert.Equal(Own, Body(handler).GetProperty("from").GetProperty("email").GetString());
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
