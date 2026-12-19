using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Emailit;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>EIT-001 to EIT-010 and EIT-015 (docs/specs/emailit.md).</summary>
public class EmailitProviderTests
{
    private const string ApiKey = "em_not_a_real_emailit_key_for_tests";
    private const string Sender = "no-reply@mail.example.test";
    private const string Accepted = """{"object":"email","id":"em_4KYof1ZzXndZE2VPi0DgULiekG8","ids":{"user@example.test":"em_4KYof1ZzXndZE2VPi0DgULiekG8"},"status":"accepted"}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static EmailitProvider Build(FakeHttpHandler handler, string apiKey = ApiKey) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.emailit.com/") }, new EmailitOptions { ApiKey = apiKey });

    private static (EmailitProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Accepted)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string error, string message = "") => JsonSerializer.Serialize(new { error, message });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    private static string[] Texts(JsonElement list) => [.. list.EnumerateArray().Select(a => a.GetString()!)];

    // EIT-001
    [Fact]
    public async Task Posts_the_message_to_v2_emails_with_a_bearer_key_and_tracking_off()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.emailit.com/v2/emails", request.RequestUri?.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Headers.Authorization?.ToString());
        var body = Body(handler);
        Assert.Equal($"Site A <{Sender}>", body.GetProperty("from").GetString());
        Assert.Equal(["user@example.test"], Texts(body.GetProperty("to")));
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("html").GetString());
        Assert.Equal("Hi", body.GetProperty("text").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("reply_to").GetString());
        Assert.False(body.GetProperty("tracking").GetBoolean());
    }

    // EIT-001, EIT-002
    [Fact]
    public async Task Leaves_out_what_is_not_there_and_uses_the_bare_address_without_a_name()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null, fromName: "<>"));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("html", out _));
        Assert.False(body.TryGetProperty("reply_to", out _));
        Assert.False(body.TryGetProperty("cc", out _));
        Assert.False(body.TryGetProperty("bcc", out _));
        Assert.False(body.TryGetProperty("attachments", out _));
        Assert.Equal(Sender, body.GetProperty("from").GetString());
        Assert.Equal("Hi", body.GetProperty("text").GetString());
    }

    // EIT-002
    [Fact]
    public async Task The_display_name_is_reduced_to_safe_characters()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: "Evil\" <x@evil.test>, Other"));

        Assert.Equal($"Evil xevil.test Other <{Sender}>", Body(handler).GetProperty("from").GetString());
    }

    // EIT-003
    [Fact]
    public async Task An_accepted_message_is_sent_with_its_id_and_each_recipients_id()
    {
        var (provider, _) = Create(body: """{"object":"email","id":"em_1","ids":{"user@example.test":"em_1","Two@Example.test":"em_2"},"status":"accepted"}""");

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal("em_1", result.ProviderMessageId);
        Assert.Equal(["two@example.test=em_2", "user@example.test=em_1"], result.RecipientIds!.Select(p => $"{p.Key}={p.Value}").Order());
    }

    // EIT-003
    [Theory]
    [InlineData(HttpStatusCode.Created, "{}")]
    [InlineData(HttpStatusCode.Accepted, "not json")]
    public async Task Any_success_status_is_sent_even_without_a_readable_body(HttpStatusCode status, string body)
    {
        var (provider, _) = Create(status, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Null(result.RecipientIds);
    }

    // EIT-004
    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "Insufficient credits", "")]
    [InlineData(HttpStatusCode.TooManyRequests, "Daily limit exceeded", "Daily sending limit of 100 messages has been reached.")]
    public async Task A_used_up_daily_limit_or_no_credits_is_quota_exhausted(HttpStatusCode status, string error, string message)
    {
        var (provider, _) = Create(status, Error(error, message));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    // EIT-005
    [Fact]
    public async Task The_per_second_rate_limit_is_a_temporary_failure()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, Error("Rate limit exceeded", "Too many requests. Maximum 2 messages per second allowed."));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    // EIT-006
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, "Workspace not verified")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "Domain not verified")]
    public async Task Key_workspace_and_domain_problems_are_temporary_and_need_the_owner(HttpStatusCode status, string error)
    {
        var (provider, _) = Create(status, Error(error, "fix it"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.True(result.NeedsOwner);
        Assert.Contains("API key or account", result.Detail);
    }

    // EIT-007
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "Validation failed")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "Attachment error")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "Payload Too Large")]
    public async Task Other_client_errors_are_permanent_failures_with_emailits_text(HttpStatusCode status, string error)
    {
        var (provider, _) = Create(status, Error(error, "the reason"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(error, result.Detail);
        Assert.Contains("the reason", result.Detail);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), result.Detail);
    }

    // EIT-008
    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_conflicts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("try again"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    // EIT-008
    [Fact]
    public async Task A_network_error_or_a_timeout_is_temporary_and_cancellation_propagates()
    {
        var network = Build(new FakeHttpHandler((_, _) => throw new HttpRequestException("reset")));
        Assert.Equal(SendOutcome.TransientFailure, (await network.SendAsync(Email())).Outcome);

        var timeout = Build(new FakeHttpHandler((_, _) => throw new TaskCanceledException()));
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

    // EIT-009
    [Fact]
    public async Task Failure_details_never_contain_recipients_reply_to_subject_body_file_name_or_api_key()
    {
        var message = $"Bad address user@example.test, copy@example.test or reply@example.test for 'Secret subject' key {ApiKey} body <p>Hi</p> file report.pdf";
        var (provider, _) = Create(HttpStatusCode.BadRequest, Error("Bad Request", message));

        var result = await provider.SendAsync(Many());

        foreach (var secret in new[] { "user@example.test", "copy@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>", "report.pdf" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    // EIT-010
    [Fact]
    public void Refuses_to_be_built_without_an_api_key()
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), " "));

        Assert.Contains("Emailit API key", error.Message);
    }

    // EIT-010
    [Fact]
    public async Task A_message_without_a_from_address_fails_permanently_without_calling_emailit()
    {
        var handler = new FakeHttpHandler((_, _) => throw new InvalidOperationException("Emailit must not be called."));

        var result = await Build(handler).SendAsync(Email() with { FromAddress = null });

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("no From address", result.Detail);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Sends_from_the_messages_own_from_address()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = "support@own-domain.test" });

        Assert.Equal("Site A <support@own-domain.test>", Body(handler).GetProperty("from").GetString());
    }

    private static OutgoingEmail Many() => Email() with
    {
        Others = [new Recipient("two@example.test", RecipientKind.To), new Recipient("copy@example.test", RecipientKind.Cc), new Recipient("hidden@example.test", RecipientKind.Bcc)],
        Attachments = [new EmailAttachment("report.pdf", "application/pdf", "%PDF"u8.ToArray())],
    };

    // EIT-015
    [Fact]
    public async Task Sends_to_cc_bcc_and_files_in_emailits_fields()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Many());

        var body = Body(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Texts(body.GetProperty("to")));
        Assert.Equal(["copy@example.test"], Texts(body.GetProperty("cc")));
        Assert.Equal(["hidden@example.test"], Texts(body.GetProperty("bcc")));
        var file = Assert.Single(body.GetProperty("attachments").EnumerateArray());
        Assert.Equal("report.pdf", file.GetProperty("filename").GetString());
        Assert.Equal("application/pdf", file.GetProperty("content_type").GetString());
        Assert.Equal(Convert.ToBase64String("%PDF"u8.ToArray()), file.GetProperty("content").GetString());
    }
}
