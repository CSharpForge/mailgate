using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Brevo;

namespace Mailgate.Infrastructure.Tests.Providers;

public class BrevoProviderTests
{
    private const string ApiKey = "not-a-real-brevo-key-for-tests";
    private const string Sender = "no-reply@mail.example.test";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static (BrevoProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.Created, string body = """{"messageId":"<1@relay>"}""")
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static BrevoProvider Build(FakeHttpHandler handler, string apiKey = ApiKey) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.brevo.com/v3/") }, new BrevoOptions { ApiKey = apiKey });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    [Fact]
    public async Task Posts_the_message_to_brevo_with_the_api_key_header()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.brevo.com/v3/smtp/email", request.RequestUri?.ToString());
        Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("api-key")));
        var body = Body(handler);
        Assert.Equal(Sender, body.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("Site A", body.GetProperty("sender").GetProperty("name").GetString());
        Assert.Equal("user@example.test", Assert.Single(body.GetProperty("to").EnumerateArray()).GetProperty("email").GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("htmlContent").GetString());
        Assert.Equal("Hi", body.GetProperty("textContent").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("replyTo").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Leaves_out_the_reply_to_when_there_is_none_and_shortens_a_long_display_name_to_70_characters()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(replyTo: null, fromName: new string('N', 100)));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("replyTo", out _));
        Assert.Equal(70, body.GetProperty("sender").GetProperty("name").GetString()!.Length);
    }

    [Fact]
    public async Task A_text_only_message_also_gets_an_html_body_made_from_the_escaped_text()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, text: "Line one <b>&</b>\nLine two"));

        var body = Body(handler);
        Assert.Equal("Line one <b>&</b>\nLine two", body.GetProperty("textContent").GetString());
        Assert.Equal("<p>Line one &lt;b&gt;&amp;&lt;/b&gt;<br>Line two</p>", body.GetProperty("htmlContent").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task Success_statuses_are_reported_as_sent(HttpStatusCode status)
    {
        var (provider, _) = Create(status);

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_429_is_reported_as_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, """{"code":"too_many_requests","message":"slow down"}""");

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData("not_enough_credits")]
    [InlineData("Insufficient credits")]
    public async Task A_400_about_credits_is_reported_as_quota_exhausted(string code)
    {
        var (provider, _) = Create(HttpStatusCode.BadRequest, $$"""{"code":"{{code}}","message":"No credits left"}""");

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_parameter")]
    [InlineData(HttpStatusCode.BadRequest, "missing_parameter")]
    [InlineData(HttpStatusCode.NotFound, "document_not_found")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "unprocessable_entity")]
    public async Task Other_client_errors_are_permanent_failures_naming_the_code(HttpStatusCode status, string code)
    {
        var (provider, _) = Create(status, $$"""{"code":"{{code}}","message":"bad field"}""");

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(code, result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, "permission_denied")]
    [InlineData(HttpStatusCode.BadRequest, "unauthorized")]
    [InlineData(HttpStatusCode.BadRequest, "api-key not found")]
    [InlineData(HttpStatusCode.BadRequest, "Authentication failed")]
    [InlineData(HttpStatusCode.BadRequest, "permission_denied")]
    [InlineData(HttpStatusCode.BadRequest, "account_under_validation")]
    public async Task Key_and_account_problems_are_temporary_so_messages_wait_for_the_owner_to_fix_them(HttpStatusCode status, string code)
    {
        var (provider, _) = Create(status, $$"""{"code":"{{code}}","message":"nope"}""");

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, "upstream down");

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_network_error_is_a_temporary_failure()
    {
        var provider = Build(new FakeHttpHandler((_, _) => throw new HttpRequestException("connection reset")));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_timeout_is_a_temporary_failure()
    {
        var provider = Build(new FakeHttpHandler((_, _) => throw new TaskCanceledException("timed out")));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task Cancellation_requested_by_the_caller_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        var provider = Build(new FakeHttpHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.Created);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SendAsync(Email(), cts.Token));
    }

    [Fact]
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_api_key()
    {
        var message = $"Invalid address user@example.test or reply@example.test for 'Secret subject' key {ApiKey} body <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { code = "invalid_parameter", message }));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Fact]
    public async Task A_response_that_is_not_json_still_gives_a_short_safe_detail()
    {
        var (provider, _) = Create(HttpStatusCode.BadGateway, "<html>user@example.test " + new string('x', 5000) + "</html>");

        var result = await provider.SendAsync(Email());

        Assert.DoesNotContain("user@example.test", result.Detail);
        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", "Brevo API key")]
    [InlineData("  ", "Brevo API key")]
    public void Refuses_to_be_built_without_an_api_key(string apiKey, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task A_success_returns_the_brevo_message_id_without_angle_brackets()
    {
        var (provider, _) = Create(HttpStatusCode.Created, """{"messageId":"<201798300811.5787683@relay.domain.com>"}""");

        var result = await provider.SendAsync(Email());

        Assert.Equal("201798300811.5787683@relay.domain.com", result.ProviderMessageId);
    }

    [Fact]
    public async Task A_success_with_only_a_list_of_ids_returns_the_first_and_one_with_none_still_succeeds()
    {
        var (list, _) = Create(HttpStatusCode.Created, """{"messageIds":["first","second"]}""");
        var (none, _) = Create(HttpStatusCode.Created, "{}");

        Assert.Equal("first", (await list.SendAsync(Email())).ProviderMessageId);
        var empty = await none.SendAsync(Email());
        Assert.Equal(SendOutcome.Sent, empty.Outcome);
        Assert.Null(empty.ProviderMessageId);
    }


    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = Own });

        Assert.Equal(Own, Body(handler).GetProperty("sender").GetProperty("email").GetString());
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

    // BRV-016
    [Fact]
    public async Task Sends_to_cc_bcc_and_files_in_brevos_fields()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Many());

        var body = Body(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Emails(body.GetProperty("to")));
        Assert.Equal(["copy@example.test"], Emails(body.GetProperty("cc")));
        Assert.Equal(["hidden@example.test"], Emails(body.GetProperty("bcc")));
        var file = Assert.Single(body.GetProperty("attachment").EnumerateArray());
        Assert.Equal("report.pdf", file.GetProperty("name").GetString());
        Assert.Equal(Convert.ToBase64String("%PDF"u8.ToArray()), file.GetProperty("content").GetString());
        Assert.False(Body(handler).TryGetProperty("attachments", out _));
    }

    [Fact]
    public async Task Leaves_out_cc_bcc_and_files_when_there_are_none()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var body = Body(handler);
        Assert.False(body.TryGetProperty("cc", out _));
        Assert.False(body.TryGetProperty("bcc", out _));
        Assert.False(body.TryGetProperty("attachment", out _));
    }
}
