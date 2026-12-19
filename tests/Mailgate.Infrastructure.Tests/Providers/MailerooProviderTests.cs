using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Maileroo;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>MLR-001 to MLR-011 (docs/specs/maileroo.md).</summary>
public class MailerooProviderTests
{
    private const string ApiKey = "not-a-real-maileroo-sending-key";
    private const string Sender = "no-reply@mail.example.test";
    private const string Accepted = """{"success":true,"message":"The email has been scheduled for delivery.","data":{"reference_id":"c843204e3af03193bd14f339"}}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static MailerooProvider Build(FakeHttpHandler handler, string apiKey = ApiKey) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://smtp.maileroo.com/api/v2/") }, new MailerooOptions { ApiKey = apiKey });

    private static (MailerooProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Accepted)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { success = false, message, data = (object?)null });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_maileroo_with_the_api_key_header()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://smtp.maileroo.com/api/v2/emails", request.RequestUri?.ToString());
        Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("X-Api-Key")));
        var body = Body(handler);
        Assert.Equal(Sender, body.GetProperty("from").GetProperty("address").GetString());
        Assert.Equal("Site A", body.GetProperty("from").GetProperty("display_name").GetString());
        Assert.Equal("user@example.test", Assert.Single(body.GetProperty("to").EnumerateArray()).GetProperty("address").GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("html").GetString());
        Assert.Equal("Hi", body.GetProperty("plain").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("reply_to").GetProperty("address").GetString());
        Assert.False(body.GetProperty("tracking").GetBoolean());
    }

    [Fact]
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null, fromName: "<>"));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("html", out _));
        Assert.False(body.TryGetProperty("reply_to", out _));
        Assert.False(body.GetProperty("from").TryGetProperty("display_name", out _));
    }

    [Fact]
    public async Task The_display_name_is_reduced_to_safe_characters()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: "Evil\" <x@evil.test>, Other"));

        Assert.Equal("Evil xevil.test Other", Body(handler).GetProperty("from").GetProperty("display_name").GetString());
    }

    [Fact]
    public async Task A_success_is_sent_with_the_reference_id()
    {
        var (provider, _) = Create();

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal("c843204e3af03193bd14f339", result.ProviderMessageId);
    }

    [Fact]
    public async Task A_success_status_that_says_it_failed_is_a_temporary_failure()
    {
        var (provider, _) = Create(HttpStatusCode.OK, Error("We were unable to queue your email."));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "anything")]
    [InlineData(HttpStatusCode.TooManyRequests, "Monthly limit reached")]
    [InlineData(HttpStatusCode.Forbidden, "You have no credits left")]
    public async Task A_used_up_quota_is_reported_as_quota_exhausted(HttpStatusCode status, string message)
    {
        var (provider, _) = Create(status, Error(message));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task Any_other_429_is_temporary()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("Slow down"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Key_and_account_problems_are_temporary(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("Authentication failed"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "The from address must be a verified domain")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "The email payload exceeds the maximum size.")]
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
        var (provider, _) = Create(status, Error("We were unable to queue your email. Please try again."));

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
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_api_key()
    {
        var message = $"Bad address user@example.test or reply@example.test for 'Secret subject' key {ApiKey} body <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.BadRequest, Error(message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }
    }

    [Theory]
    [InlineData("", "Maileroo sending key")]
    public void Refuses_to_be_built_without_a_key(string apiKey, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = "support@own-domain.test" });

        Assert.Equal("support@own-domain.test", Body(handler).GetProperty("from").GetProperty("address").GetString());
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

    // MLR-015
    [Fact]
    public async Task Sends_to_cc_bcc_and_files_in_maileroos_fields()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Many());

        var body = Body(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Emails(body.GetProperty("to"), "address"));
        Assert.Equal(["copy@example.test"], Emails(body.GetProperty("cc"), "address"));
        Assert.Equal(["hidden@example.test"], Emails(body.GetProperty("bcc"), "address"));
        var file = Assert.Single(body.GetProperty("attachments").EnumerateArray());
        Assert.Equal("report.pdf", file.GetProperty("file_name").GetString());
        Assert.Equal("application/pdf", file.GetProperty("content_type").GetString());
        Assert.Equal(Convert.ToBase64String("%PDF"u8.ToArray()), file.GetProperty("content").GetString());
    }
}
