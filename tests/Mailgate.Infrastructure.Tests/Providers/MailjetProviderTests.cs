using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Mailjet;

namespace Mailgate.Infrastructure.Tests.Providers;

public class MailjetProviderTests
{
    private const string Key = "not-a-real-mailjet-key";
    private const string Secret = "not-a-real-mailjet-secret";
    private const string Sender = "no-reply@mail.example.test";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test") =>
        new("user@example.test", "Site A", replyTo, "Secret subject", html, text, Sender);

    private static MailjetProvider Build(FakeHttpHandler handler, string key = Key, string secret = Secret) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.mailjet.com/v3.1/") }, new MailjetOptions { ApiKey = key, SecretKey = secret });

    private static (MailjetProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status, string body)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private const string Success = """{"Messages":[{"Status":"success","To":[{"Email":"user@example.test","MessageID":1}]}]}""";

    private static string MessageError(string code, int statusCode, string message = "problem") =>
        JsonSerializer.Serialize(new { Messages = new[] { new { Status = "error", Errors = new[] { new { ErrorCode = code, StatusCode = statusCode, ErrorMessage = message } } } } });

    private static string TopLevelError(string code, int statusCode, string message = "problem") =>
        JsonSerializer.Serialize(new { ErrorIdentifier = "x", ErrorCode = code, ErrorMessage = message, StatusCode = statusCode });

    private static JsonElement Message(FakeHttpHandler handler) =>
        JsonDocument.Parse(handler.Bodies.Single()).RootElement.GetProperty("Messages").EnumerateArray().Single();

    [Fact]
    public async Task Posts_one_message_to_the_send_api_with_basic_authentication()
    {
        var (provider, handler) = Create(HttpStatusCode.OK, Success);

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.mailjet.com/v3.1/send", request.RequestUri?.ToString());
        Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
        Assert.Equal($"{Key}:{Secret}", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
        var message = Message(handler);
        Assert.Equal(Sender, message.GetProperty("From").GetProperty("Email").GetString());
        Assert.Equal("Site A", message.GetProperty("From").GetProperty("Name").GetString());
        Assert.Equal("user@example.test", Assert.Single(message.GetProperty("To").EnumerateArray()).GetProperty("Email").GetString());
        Assert.Equal("Secret subject", message.GetProperty("Subject").GetString());
        Assert.Equal("<p>Hi</p>", message.GetProperty("HTMLPart").GetString());
        Assert.Equal("Hi", message.GetProperty("TextPart").GetString());
        Assert.Equal("reply@example.test", message.GetProperty("ReplyTo").GetProperty("Email").GetString());
    }

    [Fact]
    public async Task Leaves_out_the_parts_and_reply_to_that_are_not_there()
    {
        var (provider, handler) = Create(HttpStatusCode.OK, Success);

        await provider.SendAsync(Email(html: null, replyTo: null));

        var message = Message(handler);
        Assert.False(message.TryGetProperty("HTMLPart", out _));
        Assert.False(message.TryGetProperty("ReplyTo", out _));
        Assert.Equal("Hi", message.GetProperty("TextPart").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Created)]
    public async Task A_success_answer_is_reported_as_sent(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Success);

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_2xx_whose_message_status_is_error_is_classified_by_that_error()
    {
        var (quota, _) = Create(HttpStatusCode.OK, MessageError("any-code", 429));
        var (key, _) = Create(HttpStatusCode.OK, MessageError("send-0008", 403));
        var (bad, _) = Create(HttpStatusCode.OK, MessageError("mj-0013", 400));

        Assert.Equal(SendOutcome.QuotaExceeded, (await quota.SendAsync(Email())).Outcome);
        Assert.Equal(SendOutcome.TransientFailure, (await key.SendAsync(Email())).Outcome);
        var rejected = await bad.SendAsync(Email());
        Assert.Equal(SendOutcome.PermanentFailure, rejected.Outcome);
        Assert.Contains("mj-0013", rejected.Detail);
    }

    [Fact]
    public async Task A_429_is_reported_as_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.TooManyRequests, "{}");

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "mj-0015")]
    [InlineData(HttpStatusCode.Unauthorized, "mj-0001")]
    [InlineData(HttpStatusCode.Forbidden, "send-0006")]
    [InlineData(HttpStatusCode.Forbidden, "send-0007")]
    [InlineData(HttpStatusCode.Forbidden, "send-0008")]
    [InlineData(HttpStatusCode.BadRequest, "send-0008")]
    public async Task Credential_account_and_sender_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status, string code)
    {
        var (provider, _) = Create(status, TopLevelError(code, (int)status));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "mj-0002")]
    [InlineData(HttpStatusCode.BadRequest, "send-0003")]
    [InlineData(HttpStatusCode.BadRequest, "mj-0013")]
    [InlineData(HttpStatusCode.NotFound, "mj-0099")]
    public async Task Other_client_errors_are_permanent_failures_naming_the_code(HttpStatusCode status, string code)
    {
        var (provider, _) = Create(status, TopLevelError(code, (int)status));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(code, result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Timeouts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, "oops");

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
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_credentials()
    {
        var message = $"Bad user@example.test / reply@example.test / 'Secret subject' / {Key} / {Secret} / <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.BadRequest, TopLevelError("mj-0005", 400, message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", Key, Secret, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", Secret, "Mailjet API key")]
    [InlineData(Key, "", "Mailjet secret key")]
    [InlineData(Key, "  ", "Mailjet secret key")]
    public void Refuses_to_be_built_without_credentials(string key, string secret, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), key, secret));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task A_success_returns_the_first_recipients_message_id()
    {
        var (provider, _) = Create(HttpStatusCode.OK, Success);

        Assert.Equal("1", (await provider.SendAsync(Email())).ProviderMessageId);
    }


    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create(HttpStatusCode.OK, Success);

        await provider.SendAsync(Email() with { FromAddress = Own });

        Assert.Equal(Own, Message(handler).GetProperty("From").GetProperty("Email").GetString());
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

    // MLJ-014
    [Fact]
    public async Task Sends_to_cc_bcc_and_files_in_mailjets_fields()
    {
        var (provider, handler) = Create(HttpStatusCode.OK, """{"Messages":[{"Status":"success"}]}""");

        await provider.SendAsync(Many());

        var message = Message(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Emails(message.GetProperty("To"), "Email"));
        Assert.Equal(["copy@example.test"], Emails(message.GetProperty("Cc"), "Email"));
        Assert.Equal(["hidden@example.test"], Emails(message.GetProperty("Bcc"), "Email"));
        var file = Assert.Single(message.GetProperty("Attachments").EnumerateArray());
        Assert.Equal("application/pdf", file.GetProperty("ContentType").GetString());
        Assert.Equal("report.pdf", file.GetProperty("Filename").GetString());
        Assert.Equal(Convert.ToBase64String("%PDF"u8.ToArray()), file.GetProperty("Base64Content").GetString());
    }

    // MLJ-015
    [Fact]
    public async Task Keeps_the_message_id_mailjet_gives_each_recipient()
    {
        var (provider, _) = Create(HttpStatusCode.OK, """
            {"Messages":[{"Status":"success",
              "To":[{"Email":"user@example.test","MessageID":101},{"Email":"Two@Example.test","MessageID":102}],
              "Cc":[{"Email":"copy@example.test","MessageID":103}],
              "Bcc":[{"Email":"hidden@example.test","MessageID":104}]}]}
            """);

        var result = await provider.SendAsync(Many());

        Assert.Equal("101", result.ProviderMessageId);
        Assert.Equal(
            ["copy@example.test=103", "hidden@example.test=104", "two@example.test=102", "user@example.test=101"],
            result.RecipientIds!.Select(p => $"{p.Key}={p.Value}").Order());
    }
}
