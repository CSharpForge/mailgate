using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Mailtrap;

namespace Mailgate.Infrastructure.Tests.Providers;

public class MailtrapProviderTests
{
    private const string Token = "not-a-real-mailtrap-token";
    private const string Sender = "no-reply@mail.example.test";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test") =>
        new("user@example.test", "Site A", replyTo, "Secret subject", html, text);

    private static MailtrapProvider Build(FakeHttpHandler handler, string token = Token, string sender = Sender) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://send.api.mailtrap.io/api/") }, new MailtrapOptions { ApiToken = token, SenderAddress = sender });

    private static (MailtrapProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = """{"success":true,"message_ids":["1"]}""")
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Errors(params string[] errors) => JsonSerializer.Serialize(new { success = false, errors });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_the_sending_api_with_a_bearer_token_and_a_user_agent()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://send.api.mailtrap.io/api/send", request.RequestUri?.ToString());
        Assert.Equal($"Bearer {Token}", request.Headers.Authorization?.ToString());
        Assert.StartsWith("mailgate/", request.Headers.UserAgent.ToString());
        var body = Body(handler);
        Assert.Equal(Sender, body.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal("Site A", body.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal("user@example.test", Assert.Single(body.GetProperty("to").EnumerateArray()).GetProperty("email").GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("html").GetString());
        Assert.Equal("Hi", body.GetProperty("text").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("reply_to").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Leaves_out_empty_bodies_and_a_missing_reply_to()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: "", replyTo: null));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("html", out _));
        Assert.False(body.TryGetProperty("reply_to", out _));
        Assert.Equal("Hi", body.GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_success_answer_is_reported_as_sent()
    {
        var (provider, _) = Create();

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_429_is_reported_as_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Errors("Too many requests"));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Monthly messages limit reached")]
    [InlineData(HttpStatusCode.BadRequest, "Daily limit reached for this account")]
    [InlineData(HttpStatusCode.PaymentRequired, "Messages limit reached")]
    public async Task A_4xx_that_says_a_limit_was_reached_is_reported_as_quota_exhausted(HttpStatusCode status, string text)
    {
        var (provider, _) = Create(status, Errors(text));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, "Domain is not verified")]
    public async Task Token_and_domain_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status, string text)
    {
        var (provider, _) = Create(status, Errors(text));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Other_client_errors_are_permanent_failures_with_the_shortened_error_text(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Errors("'to' is invalid", "subject is required"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("'to' is invalid", result.Detail);
        Assert.Contains("subject is required", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Errors("Internal server error"));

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
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_token()
    {
        var text = $"Bad user@example.test / reply@example.test / 'Secret subject' / {Token} / <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.BadRequest, Errors(text));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", Token, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", Sender, "Mailtrap API token")]
    [InlineData("  ", Sender, "Mailtrap API token")]
    [InlineData(Token, "", "From address")]
    [InlineData(Token, "Name <a@example.test>", "From address")]
    public void Refuses_to_be_built_without_a_token_or_with_a_bad_sender_address(string token, string sender, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), token, sender));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task A_success_returns_the_first_message_id_and_a_body_without_ids_still_succeeds()
    {
        var (provider, _) = Create();
        var (bare, _) = Create(HttpStatusCode.OK, """{"success":true}""");

        Assert.Equal("1", (await provider.SendAsync(Email())).ProviderMessageId);
        var result = await bare.SendAsync(Email());
        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Null(result.ProviderMessageId);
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
}
