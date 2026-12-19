using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Resend;

namespace Mailgate.Infrastructure.Tests.Providers;

public class ResendProviderTests
{
    private const string ApiKey = "not-a-real-resend-key-for-tests";
    private const string Sender = "no-reply@mail.example.test";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static ResendProvider Build(FakeHttpHandler handler, string apiKey = ApiKey) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.resend.com/") }, new ResendOptions { ApiKey = apiKey });

    private static (ResendProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = """{"id":"abc"}""")
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string name, string message = "problem") => JsonSerializer.Serialize(new { name, message, statusCode = 0 });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_resend_with_a_bearer_key()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.resend.com/emails", request.RequestUri?.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Headers.Authorization?.ToString());
        var body = Body(handler);
        Assert.Equal($"Site A <{Sender}>", body.GetProperty("from").GetString());
        Assert.Equal("user@example.test", Assert.Single(body.GetProperty("to").EnumerateArray()).GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("html").GetString());
        Assert.Equal("Hi", body.GetProperty("text").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("reply_to").GetString());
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
    [InlineData("Site A", "Site A <no-reply@mail.example.test>")]
    [InlineData("Bob's Café & Co.", "Bob's Café & Co. <no-reply@mail.example.test>")]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other <no-reply@mail.example.test>")]
    [InlineData("<>\"", "no-reply@mail.example.test")]
    [InlineData("   ", "no-reply@mail.example.test")]
    public async Task The_display_name_is_reduced_to_safe_characters(string name, string expectedFrom)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.Equal(expectedFrom, Body(handler).GetProperty("from").GetString());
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

    [Theory]
    [InlineData("daily_quota_exceeded")]
    [InlineData("monthly_quota_exceeded")]
    public async Task A_429_for_a_used_up_quota_is_reported_as_quota_exhausted(string name)
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error(name));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData("rate_limit_exceeded")]
    [InlineData("something_else")]
    public async Task Any_other_429_is_a_temporary_failure_not_a_used_up_quota(string name)
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error(name));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "missing_api_key")]
    [InlineData(HttpStatusCode.Unauthorized, "validation_error")]
    [InlineData(HttpStatusCode.Forbidden, "restricted_api_key")]
    [InlineData(HttpStatusCode.Forbidden, "suspended_api_key")]
    [InlineData(HttpStatusCode.Forbidden, "validation_error")]
    public async Task Key_account_and_domain_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status, string name)
    {
        var (provider, _) = Create(status, Error(name));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "validation_error")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "missing_required_field")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "invalid_parameter")]
    [InlineData(HttpStatusCode.NotFound, "not_found")]
    public async Task Other_client_errors_are_permanent_failures_naming_the_error(HttpStatusCode status, string name)
    {
        var (provider, _) = Create(status, Error(name));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(name, result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_conflicts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("application_error"));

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
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Error("invalid_parameter", message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", "Resend API key")]
    [InlineData("  ", "Resend API key")]
    public void Refuses_to_be_built_without_an_api_key(string apiKey, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task A_success_returns_the_email_id()
    {
        var (provider, _) = Create(HttpStatusCode.OK, """{"id":"49a3999c-0ce1-4ea6-ab68-afcd6dc2e794"}""");

        Assert.Equal("49a3999c-0ce1-4ea6-ab68-afcd6dc2e794", (await provider.SendAsync(Email())).ProviderMessageId);
    }


    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = Own });

        Assert.Equal($"Site A <{Own}>", Body(handler).GetProperty("from").GetString());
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

    // RSD-016
    [Fact]
    public async Task Sends_to_cc_bcc_and_files_in_resends_fields()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Many());

        var body = Body(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Emails(body.GetProperty("to")));
        Assert.Equal(["copy@example.test"], Emails(body.GetProperty("cc")));
        Assert.Equal(["hidden@example.test"], Emails(body.GetProperty("bcc")));
        var file = Assert.Single(body.GetProperty("attachments").EnumerateArray());
        Assert.Equal("report.pdf", file.GetProperty("filename").GetString());
        Assert.Equal("application/pdf", file.GetProperty("content_type").GetString());
        Assert.Equal(Convert.ToBase64String("%PDF"u8.ToArray()), file.GetProperty("content").GetString());
    }
}
