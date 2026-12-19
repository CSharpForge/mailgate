using System.Net;
using System.Text.Json;

namespace Mailgate.Client.Tests;

public class MailgateClientTests
{
    private const string Key = "not-a-real-site-key-for-tests";
    private static readonly Guid MessageId = Guid.Parse("3f2b8a52-6d1c-4a34-9f0e-1b7c5d2a8e11");

    private static MailgateClient Create(ScriptedHandler handler, int maxRetries = 2, string baseAddress = "https://mail.example.test/") =>
        new(
            new HttpClient(handler),
            new MailgateClientOptions
            {
                BaseAddress = new Uri(baseAddress),
                ApiKey = Key,
                MaxRetries = maxRetries,
                RetryDelay = TimeSpan.FromMilliseconds(1),
            });

    private static MailgateMessage Message(string? idempotencyKey = null) =>
        new("user@example.test", "Secret subject", "<p>Secret body</p>", "Secret body", "reply@example.test", idempotencyKey);

    private static string Accepted() => $$"""{"id":"{{MessageId}}","status":"Queued"}""";

    private static string KeyOf(HttpRequestMessage request) => Assert.Single(request.Headers.GetValues("Idempotency-Key"));

    [Fact]
    public async Task Posts_the_message_with_the_api_key_and_a_generated_idempotency_key()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted());

        await Create(handler).SendAsync(Message());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://mail.example.test/v1/emails", request.RequestUri?.ToString());
        Assert.Equal(Key, Assert.Single(request.Headers.GetValues("X-Api-Key")));
        Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
        Assert.Matches("^[0-9a-f]{32}$", KeyOf(request));
        var body = JsonDocument.Parse(handler.Bodies.Single()).RootElement;
        Assert.Equal("user@example.test", body.GetProperty("to").GetString());
        Assert.Equal("Secret subject", body.GetProperty("subject").GetString());
        Assert.Equal("<p>Secret body</p>", body.GetProperty("htmlBody").GetString());
        Assert.Equal("Secret body", body.GetProperty("textBody").GetString());
        Assert.Equal("reply@example.test", body.GetProperty("replyTo").GetString());
        Assert.False(body.TryGetProperty("idempotencyKey", out _));
    }

    [Fact]
    public async Task Leaves_out_the_fields_that_are_not_set_and_uses_the_callers_idempotency_key()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted());

        await Create(handler).SendAsync(new MailgateMessage("user@example.test", "Hi", TextBody: "Hi", IdempotencyKey: "order-42"));

        var body = JsonDocument.Parse(handler.Bodies.Single()).RootElement;
        Assert.False(body.TryGetProperty("htmlBody", out _));
        Assert.False(body.TryGetProperty("replyTo", out _));
        Assert.Equal("order-42", KeyOf(handler.Requests.Single()));
    }

    // CLN-017: a template instead of a subject and bodies.
    [Fact]
    public async Task A_template_message_sends_the_template_and_values_and_no_subject_or_bodies()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted());
        var message = MailgateMessage.FromTemplate("user@example.test", "welcome", new Dictionary<string, object?> { ["name"] = "Ada", ["count"] = 3, ["vip"] = true });

        await Create(handler).SendAsync(message);

        var body = JsonDocument.Parse(handler.Bodies.Single()).RootElement;
        Assert.Equal("welcome", body.GetProperty("template").GetString());
        Assert.Equal("""{"name":"Ada","count":3,"vip":true}""", body.GetProperty("values").GetRawText());
        Assert.False(body.TryGetProperty("subject", out _));
        Assert.False(body.TryGetProperty("htmlBody", out _));
        Assert.False(body.TryGetProperty("textBody", out _));
    }

    // CLN-018
    [Fact]
    public async Task Several_recipients_and_files_are_sent_and_one_to_address_stays_a_string()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted()).Respond(HttpStatusCode.Accepted, Accepted());
        var message = Message() with
        {
            MoreTo = ["two@example.test"],
            Cc = ["copy@example.test"],
            Bcc = ["hidden@example.test"],
            Attachments = [new MailgateAttachment("report.pdf", "%PDF"u8.ToArray(), "application/pdf"), new MailgateAttachment("data.csv", [1])],
        };

        await Create(handler).SendAsync(message);
        await Create(handler).SendAsync(Message());

        var body = JsonDocument.Parse(handler.Bodies[0]).RootElement;
        Assert.Equal("""["user@example.test","two@example.test"]""", body.GetProperty("to").GetRawText());
        Assert.Equal("""["copy@example.test"]""", body.GetProperty("cc").GetRawText());
        Assert.Equal("""["hidden@example.test"]""", body.GetProperty("bcc").GetRawText());
        var files = body.GetProperty("attachments").EnumerateArray().ToList();
        Assert.Equal(("report.pdf", "application/pdf", Convert.ToBase64String("%PDF"u8.ToArray())),
            (files[0].GetProperty("filename").GetString(), files[0].GetProperty("contentType").GetString(), files[0].GetProperty("content").GetString()));
        Assert.False(files[1].TryGetProperty("contentType", out _));

        var plain = JsonDocument.Parse(handler.Bodies[1]).RootElement;
        Assert.Equal(JsonValueKind.String, plain.GetProperty("to").ValueKind);
        Assert.False(plain.TryGetProperty("cc", out _));
        Assert.False(plain.TryGetProperty("attachments", out _));
    }

    [Fact]
    public async Task The_status_lists_each_recipient()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.OK, $$"""
            {"id":"{{MessageId}}","status":"Sent","attempts":0,"recipients":[
              {"kind":"To","suppressed":false,"delivery":"Delivered"},{"kind":"Cc","suppressed":true}]}
            """);

        var status = await Create(handler).GetStatusAsync(MessageId);

        Assert.Equal(
            [new MailgateRecipientStatus("To", false, "Delivered"), new MailgateRecipientStatus("Cc", true)],
            status!.Recipients!);
    }

    [Fact]
    public async Task A_202_is_accepted_with_the_message_id_and_a_replay_is_flagged()
    {
        var fresh = await Create(new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted())).SendAsync(Message());
        var replay = await Create(new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted(), ("Idempotent-Replayed", "true"))).SendAsync(Message());

        Assert.Equal(new MailgateSendResult.Accepted(MessageId, false), fresh);
        Assert.Equal(new MailgateSendResult.Accepted(MessageId, true), replay);
    }

    [Fact]
    public async Task A_400_lists_the_invalid_fields_and_is_not_retried()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.BadRequest, """{"title":"One or more validation errors occurred.","errors":{"to":["Must be one email address."],"subject":["Required."]}}""");

        var result = await Create(handler).SendAsync(Message());

        var invalid = Assert.IsType<MailgateSendResult.Invalid>(result);
        Assert.Equal(["Must be one email address."], invalid.Errors["to"]);
        Assert.Equal(["Required."], invalid.Errors["subject"]);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_400_without_a_readable_body_is_still_an_invalid_result()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.BadRequest, "not json");

        var result = await Create(handler).SendAsync(Message());

        Assert.Empty(Assert.IsType<MailgateSendResult.Invalid>(result).Errors);
    }

    [Fact]
    public async Task A_422_is_a_suppressed_result_with_the_reason()
    {
        var handler = new ScriptedHandler().Respond((HttpStatusCode)422, """{"title":"The recipient is suppressed and will not be mailed.","reason":"HardBounce"}""");

        var result = await Create(handler).SendAsync(Message());

        Assert.Equal(new MailgateSendResult.Suppressed("HardBounce"), result);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_rejected_key_throws_unauthorized_naming_the_settings_and_is_not_retried(HttpStatusCode status)
    {
        var handler = new ScriptedHandler().Respond(status);

        var error = await Assert.ThrowsAsync<MailgateException>(() => Create(handler).SendAsync(Message()));

        Assert.Equal(MailgateErrorKind.Unauthorized, error.Kind);
        Assert.Equal((int)status, error.StatusCode);
        Assert.Contains("Mailgate:ApiKey", error.Message);
        Assert.Contains("Mailgate:BaseAddress", error.Message);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task These_statuses_are_retried_with_the_same_idempotency_key_until_it_works(HttpStatusCode status)
    {
        var handler = new ScriptedHandler().Respond(status).Respond(status).Respond(HttpStatusCode.Accepted, Accepted());

        var result = await Create(handler).SendAsync(Message());

        Assert.IsType<MailgateSendResult.Accepted>(result);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Single(handler.Requests.Select(KeyOf).Distinct());
    }

    [Fact]
    public async Task Network_errors_and_timeouts_are_retried()
    {
        var handler = new ScriptedHandler()
            .Throw(new HttpRequestException("connection reset"))
            .Throw(new TaskCanceledException("timed out"))
            .Respond(HttpStatusCode.Accepted, Accepted());

        var result = await Create(handler).SendAsync(Message());

        Assert.IsType<MailgateSendResult.Accepted>(result);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Single(handler.Requests.Select(KeyOf).Distinct());
    }

    [Fact]
    public async Task When_the_attempts_run_out_after_server_errors_it_throws_unavailable()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.ServiceUnavailable).Respond(HttpStatusCode.ServiceUnavailable).Respond(HttpStatusCode.ServiceUnavailable);

        var error = await Assert.ThrowsAsync<MailgateException>(() => Create(handler).SendAsync(Message()));

        Assert.Equal(MailgateErrorKind.Unavailable, error.Kind);
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task When_the_attempts_run_out_after_429_it_throws_rate_limited()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.TooManyRequests).Respond(HttpStatusCode.TooManyRequests).Respond(HttpStatusCode.TooManyRequests);

        var error = await Assert.ThrowsAsync<MailgateException>(() => Create(handler).SendAsync(Message()));

        Assert.Equal(MailgateErrorKind.RateLimited, error.Kind);
        Assert.Equal(429, error.StatusCode);
    }

    [Fact]
    public async Task When_the_attempts_run_out_after_network_errors_it_throws_unavailable_without_a_status()
    {
        var handler = new ScriptedHandler().Throw(new HttpRequestException("down")).Throw(new HttpRequestException("down"));

        var error = await Assert.ThrowsAsync<MailgateException>(() => Create(handler, maxRetries: 1).SendAsync(Message()));

        Assert.Equal(MailgateErrorKind.Unavailable, error.Kind);
        Assert.Null(error.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task With_no_retries_there_is_exactly_one_attempt()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.ServiceUnavailable);

        await Assert.ThrowsAsync<MailgateException>(() => Create(handler, maxRetries: 0).SendAsync(Message()));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task Any_other_status_throws_unexpected_naming_it_and_is_not_retried(HttpStatusCode status)
    {
        var handler = new ScriptedHandler().Respond(status);

        var error = await Assert.ThrowsAsync<MailgateException>(() => Create(handler).SendAsync(Message()));

        Assert.Equal(MailgateErrorKind.Unexpected, error.Kind);
        Assert.Contains(((int)status).ToString(), error.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_cancellation_requested_by_the_caller_stops_at_once_without_retrying()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(handler).SendAsync(Message(), cts.Token));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Exception_messages_never_contain_the_key_the_recipient_the_subject_or_the_body()
    {
        var handlers = new[]
        {
            new ScriptedHandler().Respond(HttpStatusCode.Unauthorized),
            new ScriptedHandler().Respond(HttpStatusCode.NotFound, "user@example.test Secret subject"),
            new ScriptedHandler().Throw(new HttpRequestException($"failed for {Key} user@example.test")).Throw(new HttpRequestException("x")).Throw(new HttpRequestException("x")),
            new ScriptedHandler().Respond(HttpStatusCode.ServiceUnavailable, "Secret body").Respond(HttpStatusCode.ServiceUnavailable).Respond(HttpStatusCode.ServiceUnavailable),
        };

        foreach (var handler in handlers)
        {
            var error = await Assert.ThrowsAsync<MailgateException>(() => Create(handler).SendAsync(Message()));
            foreach (var secret in new[] { Key, "user@example.test", "Secret subject", "Secret body", "reply@example.test" })
            {
                Assert.DoesNotContain(secret, error.Message);
            }
        }
    }

    [Fact]
    public async Task A_path_in_the_address_is_kept_even_without_a_trailing_slash()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Accepted, Accepted());

        await Create(handler, baseAddress: "https://example.test/mail").SendAsync(Message());

        Assert.Equal("https://example.test/mail/v1/emails", handler.Requests.Single().RequestUri?.ToString());
    }

    [Fact]
    public async Task Status_gets_the_message_with_the_key_and_returns_what_mailgate_says()
    {
        var body = $$"""{"id":"{{MessageId}}","status":"Sent","attempts":1,"provider":"brevo","sentAt":"2026-12-04T10:00:00+00:00","lastError":null,"delivery":"Delivered","deliveryDetail":"250 OK","deliveryUpdatedAt":"2026-12-04T10:01:00+00:00"}""";
        var handler = new ScriptedHandler().Respond(HttpStatusCode.OK, body);

        var status = await Create(handler).GetStatusAsync(MessageId);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"https://mail.example.test/v1/emails/{MessageId}", request.RequestUri?.ToString());
        Assert.Equal(Key, Assert.Single(request.Headers.GetValues("X-Api-Key")));
        Assert.NotNull(status);
        Assert.Equal("Sent", status.Status);
        Assert.Equal(1, status.Attempts);
        Assert.Equal("brevo", status.Provider);
        Assert.Equal("Delivered", status.Delivery);
        Assert.Equal("250 OK", status.DeliveryDetail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T10:01:00+00:00"), status.DeliveryUpdatedAt);
    }

    [Fact]
    public async Task Status_of_an_unknown_message_is_null()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.NotFound);

        Assert.Null(await Create(handler).GetStatusAsync(MessageId));
    }

    [Fact]
    public async Task Status_follows_the_same_retry_and_error_rules()
    {
        var retried = new ScriptedHandler().Respond(HttpStatusCode.ServiceUnavailable).Respond(HttpStatusCode.OK, $$"""{"id":"{{MessageId}}","status":"Queued","attempts":0}""");
        var unauthorized = new ScriptedHandler().Respond(HttpStatusCode.Unauthorized);

        Assert.Equal("Queued", (await Create(retried).GetStatusAsync(MessageId))?.Status);
        Assert.Equal(2, retried.Requests.Count);
        var error = await Assert.ThrowsAsync<MailgateException>(() => Create(unauthorized).GetStatusAsync(MessageId));
        Assert.Equal(MailgateErrorKind.Unauthorized, error.Kind);
    }
}
