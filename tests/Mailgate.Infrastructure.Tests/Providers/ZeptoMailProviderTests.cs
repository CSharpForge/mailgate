using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.ZeptoMail;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>ZPM-001 to ZPM-009, ZPM-012 and ZPM-013 (docs/specs/zeptomail.md).</summary>
public class ZeptoMailProviderTests
{
    private const string Token = "wSsVR61not_a_real_zeptomail_token_for_tests";
    private const string Sender = "no-reply@mail.example.test";
    private const string Accepted = """{"data":[{"code":"EM_104","additional_info":[],"message":"Email request received"}],"message":"OK","request_id":"2d6f.11d10a6c4b2b2c2b.m1.7b0c3f40-ab12-11ee-9d46-525400e3c1b1.18d0","object":"email"}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text, Sender);

    private static ZeptoMailProvider Build(FakeHttpHandler handler, string token = Token) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://cpaas.zoho.com/") }, new ZeptoMailOptions { Token = token });

    private static (ZeptoMailProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.Created, string body = Accepted)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    /// <summary>ZeptoMail's error shape with details: <c>{"error":{"code","details":[{"code","message","target"}],"message"}}</c>.</summary>
    private static string Error(string code, string subCode = "", string message = "the reason") =>
        JsonSerializer.Serialize(new
        {
            error = new
            {
                code,
                details = subCode.Length == 0 ? [] : new[] { new { code = subCode, message, target = "from" } },
                message = "Request failed",
                request_id = "req-1",
            },
        });

    /// <summary>The shorter shape ZeptoMail's API page shows: <c>{"data":{"error_code","message"},"message":"error"}</c>.</summary>
    private static string DataError(string code, string message = "Invalid request") =>
        JsonSerializer.Serialize(new { data = new { error_code = code, message }, message = "error" });

    private static JsonElement Body(FakeHttpHandler handler) => JsonDocument.Parse(handler.Bodies.Single()).RootElement;

    private static string[] Addresses(JsonElement list) =>
        [.. list.EnumerateArray().Select(a => a.GetProperty("email_address").GetProperty("address").GetString()!)];

    // ZPM-001
    [Fact]
    public async Task Posts_the_message_to_v1_1_email_with_the_token_and_tracking_off()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://cpaas.zoho.com/v1.1/email", request.RequestUri?.ToString());
        Assert.Equal($"Zoho-enczapikey {Token}", request.Headers.Authorization?.ToString());
        var body = Body(handler);
        Assert.Equal(Sender, body.GetProperty("from").GetProperty("address").GetString());
        Assert.Equal("Site A", body.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal(["user@example.test"], Addresses(body.GetProperty("to")));
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Hi</p>", body.GetProperty("htmlbody").GetString());
        Assert.Equal("Hi", body.GetProperty("textbody").GetString());
        Assert.Equal("reply@example.test", Assert.Single(body.GetProperty("reply_to").EnumerateArray()).GetProperty("address").GetString());
        Assert.False(body.GetProperty("track_opens").GetBoolean());
        Assert.False(body.GetProperty("track_clicks").GetBoolean());
    }

    // ZPM-001, ZPM-002
    [Fact]
    public async Task Leaves_out_what_is_not_there_and_the_name_when_nothing_is_left()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null, fromName: "<>"));

        var body = Body(handler);
        Assert.False(body.TryGetProperty("htmlbody", out _));
        Assert.False(body.TryGetProperty("reply_to", out _));
        Assert.False(body.TryGetProperty("cc", out _));
        Assert.False(body.TryGetProperty("bcc", out _));
        Assert.False(body.TryGetProperty("attachments", out _));
        Assert.False(body.GetProperty("from").TryGetProperty("name", out _));
        Assert.Equal(Sender, body.GetProperty("from").GetProperty("address").GetString());
        Assert.Equal("Hi", body.GetProperty("textbody").GetString());
    }

    // ZPM-002
    [Fact]
    public async Task The_display_name_is_reduced_to_safe_characters()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: "Evil\" <x@evil.test>, Other"));

        Assert.Equal("Evil xevil.test Other", Body(handler).GetProperty("from").GetProperty("name").GetString());
    }

    // ZPM-003
    [Fact]
    public async Task An_accepted_message_is_sent_with_its_request_id()
    {
        var (provider, _) = Create();

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal("2d6f.11d10a6c4b2b2c2b.m1.7b0c3f40-ab12-11ee-9d46-525400e3c1b1.18d0", result.ProviderMessageId);
    }

    // ZPM-003
    [Theory]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.Accepted, "not json")]
    public async Task Any_success_status_is_sent_even_without_a_readable_body(HttpStatusCode status, string body)
    {
        var (provider, _) = Create(status, body);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Null(result.ProviderMessageId);
    }

    // ZPM-004
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "TM_5001", "LE_102")]
    [InlineData(HttpStatusCode.Forbidden, "TM_3601", "SM_133")]
    [InlineData(HttpStatusCode.Forbidden, "TM_3601", "SMI_115")]
    [InlineData(HttpStatusCode.PaymentRequired, "LE_101", "")]
    public async Task Used_up_or_expired_credits_and_daily_limits_are_quota_exhausted(HttpStatusCode status, string code, string subCode)
    {
        var (provider, _) = Create(status, Error(code, subCode));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    // ZPM-004
    [Fact]
    public async Task A_quota_code_in_the_short_error_shape_is_quota_exhausted()
    {
        var (provider, _) = Create(HttpStatusCode.BadRequest, DataError("LE_102", "Credits exhausted"));

        Assert.Equal(SendOutcome.QuotaExceeded, (await provider.SendAsync(Email())).Outcome);
    }

    // ZPM-005
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "TM_4001", "")]
    [InlineData(HttpStatusCode.Forbidden, "TM_4001", "")]
    [InlineData(HttpStatusCode.BadRequest, "TM_4001", "SERR_157")]
    [InlineData(HttpStatusCode.BadRequest, "TM_4001", "SM_111")]
    [InlineData(HttpStatusCode.BadRequest, "TM_4001", "SM_128")]
    [InlineData(HttpStatusCode.BadRequest, "TM_3601", "AE_101")]
    [InlineData(HttpStatusCode.BadRequest, "TM_3601", "SERR_156")]
    public async Task Token_domain_and_account_problems_are_temporary_and_need_the_owner(HttpStatusCode status, string code, string subCode)
    {
        var (provider, _) = Create(status, Error(code, subCode));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.True(result.NeedsOwner);
        Assert.Contains("API key or account", result.Detail);
    }

    // ZPM-006
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "TM_3201", "GE_102")]
    [InlineData(HttpStatusCode.BadRequest, "TM_4001", "SM_113")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "TM_8001", "SM_129")]
    public async Task Other_client_errors_are_permanent_failures_with_zeptomails_code_and_text(HttpStatusCode status, string code, string subCode)
    {
        var (provider, _) = Create(status, Error(code, subCode, "the reason"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(subCode, result.Detail);
        Assert.Contains("the reason", result.Detail);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), result.Detail);
    }

    // ZPM-006
    [Fact]
    public async Task The_short_error_shape_is_named_too()
    {
        var (provider, _) = Create(HttpStatusCode.BadRequest, DataError("TM_3004", "Invalid request"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("TM_3004", result.Detail);
        Assert.Contains("Invalid request", result.Detail);
    }

    // ZPM-007
    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_rate_limits_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("TM_9999", "", "try again"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.False(result.NeedsOwner);
    }

    // ZPM-007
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
            return new HttpResponseMessage(HttpStatusCode.Created);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.SendAsync(Email(), cts.Token));
    }

    // ZPM-008
    [Fact]
    public async Task Failure_details_never_contain_recipients_reply_to_subject_body_file_name_or_token()
    {
        var message = $"Bad address user@example.test, copy@example.test or reply@example.test for 'Secret subject' token {Token} body <p>Hi</p> file report.pdf";
        var (provider, _) = Create(HttpStatusCode.BadRequest, Error("TM_4001", "SM_113", message));

        var result = await provider.SendAsync(Many());

        foreach (var secret in new[] { "user@example.test", "copy@example.test", "reply@example.test", "Secret subject", Token, "<p>Hi</p>", "report.pdf" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    // ZPM-009
    [Fact]
    public void Refuses_to_be_built_without_a_token()
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), " "));

        Assert.Contains("ZeptoMail", error.Message);
        Assert.Contains("token", error.Message);
    }

    // ZPM-009, ZPM-013
    [Fact]
    public void A_token_that_is_only_the_prefix_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), "Zoho-enczapikey "));
    }

    // ZPM-009
    [Fact]
    public async Task A_message_without_a_from_address_fails_permanently_without_calling_zeptomail()
    {
        var handler = new FakeHttpHandler((_, _) => throw new InvalidOperationException("ZeptoMail must not be called."));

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

        Assert.Equal("support@own-domain.test", Body(handler).GetProperty("from").GetProperty("address").GetString());
    }

    // ZPM-013
    [Theory]
    [InlineData("Zoho-enczapikey " + Token)]
    [InlineData("  zoho-enczapikey   " + Token + " ")]
    public async Task A_token_pasted_with_its_prefix_is_sent_once_prefixed(string pasted)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(Accepted) });

        await Build(handler, pasted).SendAsync(Email());

        Assert.Equal($"Zoho-enczapikey {Token}", Assert.Single(handler.Requests).Headers.Authorization?.ToString());
    }

    private static OutgoingEmail Many() => Email() with
    {
        Others = [new Recipient("two@example.test", RecipientKind.To), new Recipient("copy@example.test", RecipientKind.Cc), new Recipient("hidden@example.test", RecipientKind.Bcc)],
        Attachments = [new EmailAttachment("report.pdf", "application/pdf", "%PDF"u8.ToArray())],
    };

    // ZPM-012
    [Fact]
    public async Task Sends_to_cc_bcc_and_files_in_zeptomails_fields()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Many());

        var body = Body(handler);
        Assert.Equal(["user@example.test", "two@example.test"], Addresses(body.GetProperty("to")));
        Assert.Equal(["copy@example.test"], Addresses(body.GetProperty("cc")));
        Assert.Equal(["hidden@example.test"], Addresses(body.GetProperty("bcc")));
        var file = Assert.Single(body.GetProperty("attachments").EnumerateArray());
        Assert.Equal("report.pdf", file.GetProperty("name").GetString());
        Assert.Equal("application/pdf", file.GetProperty("mime_type").GetString());
        Assert.Equal(Convert.ToBase64String("%PDF"u8.ToArray()), file.GetProperty("content").GetString());
    }
}
