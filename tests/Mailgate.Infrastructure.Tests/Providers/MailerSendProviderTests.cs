using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.MailerSend;

namespace Mailgate.Infrastructure.Tests.Providers;

public class MailerSendProviderTests
{
    private const string ApiToken = "mlsn.not-a-real-mailersend-token-for-tests";
    private const string Sender = "no-reply@mail.example.test";
    private const string MessageId = "5e42957d51f1d94a1070a733";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text);

    private static MailerSendProvider Build(FakeHttpHandler handler, string apiToken = ApiToken, string sender = Sender) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.mailersend.com/v1/") }, new MailerSendOptions { ApiToken = apiToken, SenderAddress = sender });

    private static (MailerSendProvider Provider, FakeHttpHandler Handler) Create(
        HttpStatusCode status = HttpStatusCode.Accepted, string body = "", string? messageId = MessageId, (string Name, string Value)[]? headers = null)
    {
        var handler = new FakeHttpHandler((_, _) =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, body.StartsWith('{') ? "application/json" : "text/plain") };
            if (messageId is not null)
            {
                response.Headers.Add("x-message-id", messageId);
            }

            foreach (var (name, value) in headers ?? [])
            {
                response.Headers.Add(name, value);
            }

            return response;
        });
        return (Build(handler), handler);
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { message });

    private static string Invalid(string field, string error) =>
        JsonSerializer.Serialize(new { message = "The given data was invalid.", errors = new Dictionary<string, string[]> { [field] = [error] } });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_mailersend_with_a_bearer_token()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.mailersend.com/v1/email", request.RequestUri?.ToString());
        Assert.Equal($"Bearer {ApiToken}", request.Headers.Authorization?.ToString());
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
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("html", out _));
        Assert.False(body.TryGetProperty("reply_to", out _));
        Assert.Equal("Hi", body.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("Site A", "Site A")]
    [InlineData("Bob's Café & Co.", "Bob's Café & Co.")]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other")]
    [InlineData("<>\"", null)]
    [InlineData("   ", null)]
    public async Task The_display_name_is_reduced_to_safe_characters(string name, string? expected)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        var from = Body(handler).GetProperty("from");
        Assert.Equal(Sender, from.GetProperty("email").GetString());
        Assert.Equal(expected, from.TryGetProperty("name", out var n) ? n.GetString() : null);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, "")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.Accepted, """{"message":"There are some warnings for your request.","warnings":[{"type":"SOME_SUPPRESSED"}]}""")]
    public async Task A_success_with_a_message_id_is_reported_as_sent(HttpStatusCode status, string body)
    {
        var (provider, _) = Create(status, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal(MessageId, result.ProviderMessageId);
    }

    [Fact]
    public async Task A_success_where_every_recipient_was_suppressed_is_a_permanent_failure()
    {
        var body = """{"message":"There are some warnings for your request.","warnings":[{"type":"ALL_SUPPRESSED","warning":"None of the recipients were sent this email."}]}""";
        var (provider, _) = Create(HttpStatusCode.Accepted, body, messageId: null);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("ALL_SUPPRESSED", result.Detail);
    }

    [Fact]
    public async Task A_429_for_the_daily_quota_is_reported_as_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("Your account reached its API daily quota limit. Upgrade to increase it. #MS42901"), messageId: null);

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_429_with_no_api_quota_left_is_reported_as_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("limit"), messageId: null, headers: [("x-apiquota-remaining", "0")]);

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_per_minute_rate_limit_is_a_temporary_failure_not_a_used_up_quota()
    {
        var (provider, _) = Create(
            HttpStatusCode.TooManyRequests, Error("Your account reached its rate limit of 120 requests/min. #MS42903"), messageId: null, headers: [("x-apiquota-remaining", "57")]);

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData("to", "Your account has reached its monthly sending overage limit. #MS42242")]
    [InlineData("to", "Your account reached its email usage limit. #MS42204")]
    [InlineData("from.email", "Your trial domain reached its email quota limit. #MS42222")]
    public async Task A_422_for_a_used_up_email_allowance_is_reported_as_quota_exhausted(string field, string error)
    {
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Invalid(field, error), messageId: null);

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "The provided API token is invalid.")]
    [InlineData(HttpStatusCode.Forbidden, "This action is unauthorized. #MS40301")]
    public async Task Key_and_account_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status, string message)
    {
        var (provider, _) = Create(status, Error(message), messageId: null);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Fact]
    public async Task An_unverified_sending_domain_is_temporary_so_messages_wait_for_the_owner()
    {
        var error = Invalid("from.email", "The from.email domain must be verified in your account to send emails. #MS42207");
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, error, messageId: null);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "MS42208")]
    [InlineData(HttpStatusCode.BadRequest, "")]
    [InlineData(HttpStatusCode.NotFound, "")]
    public async Task Other_client_errors_are_permanent_failures_naming_the_status_and_reason(HttpStatusCode status, string code)
    {
        var (provider, _) = Create(status, Invalid("to.0.email", $"The to.0.email must be a valid email address. #{code}"), messageId: null);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("HTTP " + (int)status, result.Detail);
        Assert.Contains("valid email address", result.Detail);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(409)]
    [InlineData(421)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Timeouts_conflicts_maintenance_and_server_errors_are_temporary_failures(int status)
    {
        var (provider, _) = Create((HttpStatusCode)status, Error("There is an error on our system."), messageId: null);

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
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SendAsync(Email(), cts.Token));
    }

    [Fact]
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_api_token()
    {
        var message = $"Bad address user@example.test or reply@example.test for 'Secret subject' token {ApiToken} body <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Invalid("to.0.email", message), messageId: null);

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiToken, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", Sender, "MailerSend API token")]
    [InlineData("  ", Sender, "MailerSend API token")]
    [InlineData(ApiToken, "", "From address")]
    [InlineData(ApiToken, "Name <a@example.test>", "From address")]
    public void Refuses_to_be_built_without_a_token_or_with_a_bad_sender_address(string apiToken, string sender, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiToken, sender));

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
}
