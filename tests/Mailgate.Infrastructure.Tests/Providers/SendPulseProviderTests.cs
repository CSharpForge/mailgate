using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.SendPulse;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>SPL-001 to SPL-011 and SPL-014 (docs/specs/sendpulse.md).</summary>
public class SendPulseProviderTests
{
    private const string ApiKey = "sp-not-a-real-sendpulse-key-for-tests";
    private const string Sender = "website@mail.example.test";
    private const string Accepted = """{"result":true,"id":"pzkic9-0afezp-fc"}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static SendPulseProvider Build(FakeHttpHandler handler, string apiKey = ApiKey) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.sendpulse.com/") }, new SendPulseOptions { ApiKey = apiKey });

    private static (SendPulseProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Accepted)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string message, int code = 422) => JsonSerializer.Serialize(new { message, error_code = code });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement.GetProperty("email");

    private static string Decoded(JsonElement email) => Encoding.UTF8.GetString(Convert.FromBase64String(email.GetProperty("html").GetString()!));

    // SPL-001
    [Fact]
    public async Task Posts_the_message_to_smtp_emails_with_a_bearer_key_and_base64_html()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: "<p>Grüße</p>"));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.sendpulse.com/smtp/emails", request.RequestUri?.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Headers.Authorization?.ToString());
        var email = Body(handler);
        Assert.Equal(Sender, email.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal("Site A", email.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal("user@example.test", Assert.Single(email.GetProperty("to").EnumerateArray()).GetProperty("email").GetString());
        Assert.Equal("Secret subject", email.GetProperty("subject").GetString());
        Assert.Equal("<p>Grüße</p>", Decoded(email));
        Assert.Equal("Hi", email.GetProperty("text").GetString());
        Assert.Equal("reply@example.test", email.GetProperty("reply_to").GetProperty("email").GetString());
        Assert.False(email.TryGetProperty("auto_plain_text", out _));
        Assert.False(email.TryGetProperty("cc", out _));
        Assert.False(email.TryGetProperty("bcc", out _));
        Assert.False(email.TryGetProperty("attachments_binary", out _));
    }

    [Fact]
    public async Task Leaves_out_a_reply_to_that_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(replyTo: null));

        Assert.False(Body(handler).TryGetProperty("reply_to", out _));
    }

    // SPL-002
    [Theory]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other")]
    [InlineData("<>", Sender)]
    public async Task The_display_name_is_reduced_to_safe_characters_or_becomes_the_sender_address(string name, string expected)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.Equal(expected, Body(handler).GetProperty("from").GetProperty("name").GetString());
    }

    // SPL-003
    [Fact]
    public async Task A_text_only_message_gets_an_html_body_made_from_its_encoded_text()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, text: "Line <one> & more\r\nLine two\nThree"));

        var email = Body(handler);
        Assert.Equal("Line &lt;one&gt; &amp; more<br>Line two<br>Three", Decoded(email));
        Assert.Equal("Line <one> & more\r\nLine two\nThree", email.GetProperty("text").GetString());
        Assert.False(email.TryGetProperty("auto_plain_text", out _));
    }

    [Fact]
    public async Task An_html_only_message_asks_sendpulse_to_make_the_text_part()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: "<p>Hi</p>", text: null));

        var email = Body(handler);
        Assert.Equal("<p>Hi</p>", Decoded(email));
        Assert.False(email.TryGetProperty("text", out _));
        Assert.True(email.GetProperty("auto_plain_text").GetBoolean());
    }

    // SPL-004
    [Fact]
    public async Task An_accepted_message_is_sent_with_its_id()
    {
        var (provider, _) = Create();

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal("pzkic9-0afezp-fc", result.ProviderMessageId);
    }

    [Theory]
    [InlineData("""{"result":false}""")]
    [InlineData("""{"id":"x"}""")]
    [InlineData("not json")]
    public async Task A_success_status_without_result_true_is_a_temporary_failure(string body)
    {
        var (provider, _) = Create(HttpStatusCode.OK, body);

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    // SPL-005
    [Theory]
    [InlineData("Sending quota or bandwidth exceeded")]
    [InlineData("Sending from your account is currently limited. Please try later.")]
    [InlineData("Monthly limit reached")]
    public async Task A_used_up_quota_or_a_limited_account_is_reported_as_quota_exhausted(string message)
    {
        var (provider, _) = Create(HttpStatusCode.UnprocessableEntity, Error(message));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    // SPL-006
    [Fact]
    public async Task The_request_rate_limit_is_a_temporary_failure()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, "Too many requests");

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    // SPL-007
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.Forbidden, """{"message":"Account expired","error_code":403}""")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"message":"Sender is not valid","error_code":422}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"message":"No such SMTP user, you need to create SMTP account first","error_code":400}""")]
    public async Task Key_account_and_sender_problems_are_temporary_and_need_the_owner(HttpStatusCode status, string body)
    {
        var (provider, _) = Create(status, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.True(result.NeedsOwner);
        Assert.Contains("API key or account", result.Detail);
    }

    // SPL-008
    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "Message size limit exceeded")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "Recipient email is invalid")]
    [InlineData(HttpStatusCode.BadRequest, "Badly formed incoming data")]
    public async Task Other_client_errors_are_permanent_failures_with_the_message(HttpStatusCode status, string message)
    {
        var (provider, _) = Create(status, Error(message));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(message, result.Detail);
        Assert.Contains(((int)status).ToString(), result.Detail);
    }

    // SPL-009
    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Timeouts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("try again", 500));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_network_error_or_a_timeout_is_temporary_and_cancellation_propagates()
    {
        var network = Build(new FakeHttpHandler((_, _) => throw new HttpRequestException("reset")));
        Assert.Equal(SendOutcome.TransientFailure, (await network.SendAsync(Email())).Outcome);

        var timeout = Build(new FakeHttpHandler((_, _) => throw new TaskCanceledException("timeout")));
        Assert.Equal(SendOutcome.TransientFailure, (await timeout.SendAsync(Email())).Outcome);

        using var cts = new CancellationTokenSource();
        var cancelled = Build(new FakeHttpHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.SendAsync(Email(), cts.Token));
    }

    // SPL-010
    [Fact]
    public async Task Failure_details_never_contain_a_recipient_reply_to_subject_body_file_name_or_api_key()
    {
        var message = $"Bad address user@example.test, copy@example.test or reply@example.test for 'Secret subject' key {ApiKey} body <p>Hi</p> file report.pdf";
        var (provider, _) = Create(HttpStatusCode.BadRequest, Error(message, 999));

        var result = await provider.SendAsync(Many());

        foreach (var secret in new[] { "user@example.test", "copy@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>", "report.pdf" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    // SPL-011
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Refuses_to_be_built_without_an_api_key(string apiKey)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey));

        Assert.Contains("SendPulse API key", error.Message);
    }

    // PRV-018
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
        Attachments =
        [
            new EmailAttachment("report.pdf", "application/pdf", "%PDF"u8.ToArray()),
            new EmailAttachment("report.pdf", "application/pdf", "%PDF-2"u8.ToArray()),
            new EmailAttachment("notes", "text/plain", "n"u8.ToArray()),
            new EmailAttachment("notes", "text/plain", "n2"u8.ToArray()),
        ],
    };

    private static string[] Emails(JsonElement list) => [.. list.EnumerateArray().Select(a => a.GetProperty("email").GetString()!)];

    // SPL-014
    [Fact]
    public async Task Sends_to_cc_bcc_and_every_file_under_a_name_of_its_own()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Many());

        var email = Body(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Emails(email.GetProperty("to")));
        Assert.Equal(["copy@example.test"], Emails(email.GetProperty("cc")));
        Assert.Equal(["hidden@example.test"], Emails(email.GetProperty("bcc")));
        var files = email.GetProperty("attachments_binary").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        Assert.Equal(new Dictionary<string, string?>
        {
            ["report.pdf"] = Convert.ToBase64String("%PDF"u8.ToArray()),
            ["report (2).pdf"] = Convert.ToBase64String("%PDF-2"u8.ToArray()),
            ["notes"] = Convert.ToBase64String("n"u8.ToArray()),
            ["notes (2)"] = Convert.ToBase64String("n2"u8.ToArray()),
        }, files);
    }
}
