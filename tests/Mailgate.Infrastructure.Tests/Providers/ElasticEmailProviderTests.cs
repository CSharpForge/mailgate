using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.ElasticEmail;

namespace Mailgate.Infrastructure.Tests.Providers;

public class ElasticEmailProviderTests
{
    private const string ApiKey = "not-a-real-elastic-email-key-for-tests";
    private const string Sender = "no-reply@mail.example.test";
    private const string Success = """{"TransactionID":"0f1e2d3c-transaction","MessageID":"Xb3sK9-message-id"}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text);

    private static ElasticEmailProvider Build(FakeHttpHandler handler, string apiKey = ApiKey, string sender = Sender) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.elasticemail.com/v4/") }, new ElasticEmailOptions { ApiKey = apiKey, SenderAddress = sender });

    private static (ElasticEmailProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Success)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string error) => JsonSerializer.Serialize(new { Error = error });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_elastic_email_with_the_key_in_a_header()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.elasticemail.com/v4/emails/transactional", request.RequestUri?.ToString());
        Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("X-ElasticEmail-ApiKey")));
        var body = Body(handler);
        Assert.Equal("user@example.test", Assert.Single(body.GetProperty("Recipients").GetProperty("To").EnumerateArray()).GetString());
        var content = body.GetProperty("Content");
        Assert.Equal($"Site A <{Sender}>", content.GetProperty("From").GetString());
        Assert.Equal("Secret subject", content.GetProperty("Subject").GetString());
        Assert.Equal("reply@example.test", content.GetProperty("ReplyTo").GetString());
        var parts = content.GetProperty("Body").EnumerateArray().ToList();
        Assert.Equal(2, parts.Count);
        Assert.Equal("HTML", parts[0].GetProperty("ContentType").GetString());
        Assert.Equal("<p>Hi</p>", parts[0].GetProperty("Content").GetString());
        Assert.Equal("utf-8", parts[0].GetProperty("Charset").GetString());
        Assert.Equal("PlainText", parts[1].GetProperty("ContentType").GetString());
        Assert.Equal("Hi", parts[1].GetProperty("Content").GetString());
    }

    [Fact]
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null));

        var content = Body(handler).GetProperty("Content");
        Assert.False(content.TryGetProperty("ReplyTo", out _));
        var part = Assert.Single(content.GetProperty("Body").EnumerateArray());
        Assert.Equal("PlainText", part.GetProperty("ContentType").GetString());
    }

    [Theory]
    [InlineData("Site A", "Site A <no-reply@mail.example.test>")]
    [InlineData("Bob's Café & Co.", "Bob's Café & Co. <no-reply@mail.example.test>")]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other <no-reply@mail.example.test>")]
    [InlineData("<>\"", "no-reply@mail.example.test")]
    [InlineData("   ", "no-reply@mail.example.test")]
    public async Task The_display_name_is_reduced_to_safe_characters(string name, string expectedFrom)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.Equal(expectedFrom, Body(handler).GetProperty("Content").GetProperty("From").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task Success_statuses_are_reported_as_sent(HttpStatusCode status)
    {
        var (provider, _) = Create(status);

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_412_plan_limit_is_reported_as_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.PreconditionFailed, Error("Too many emails for current billing plan."));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_429_is_a_temporary_failure_not_a_used_up_quota()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("Too many requests"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "APIKey Expired")]
    [InlineData(HttpStatusCode.BadRequest, "apikey expired")]
    [InlineData(HttpStatusCode.BadRequest, "Access Denied.")]
    [InlineData(HttpStatusCode.Unauthorized, "anything")]
    [InlineData(HttpStatusCode.Forbidden, "anything")]
    public async Task Key_and_account_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status, string error)
    {
        var (provider, _) = Create(status, Error(error));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task Other_client_errors_are_permanent_failures_naming_the_status_and_error(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("Invalid recipient address"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("HTTP " + (int)status, result.Detail);
        Assert.Contains("Invalid recipient address", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_conflicts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("server error"));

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
        var (provider, _) = Create(HttpStatusCode.BadRequest, Error(message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", Sender, "Elastic Email API key")]
    [InlineData("  ", Sender, "Elastic Email API key")]
    [InlineData(ApiKey, "", "From address")]
    [InlineData(ApiKey, "Name <a@example.test>", "From address")]
    public void Refuses_to_be_built_without_an_api_key_or_with_a_bad_sender_address(string apiKey, string sender, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey, sender));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task A_success_returns_the_message_id()
    {
        var (provider, _) = Create();

        Assert.Equal("Xb3sK9-message-id", (await provider.SendAsync(Email())).ProviderMessageId);
    }


    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = Own });

        Assert.Equal($"Site A <{Own}>", Body(handler).GetProperty("Content").GetProperty("From").GetString());
    }
}
