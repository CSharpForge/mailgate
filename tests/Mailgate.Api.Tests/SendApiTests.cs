using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mailgate.Core.Queue;

namespace Mailgate.Api.Tests;

public class SendApiTests : IDisposable
{
    private readonly MailgateFactory _factory = new();
    private readonly HttpClient _client;

    public SendApiTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static object ValidBody(string subject = "Hello") => new
    {
        to = "user@example.test",
        subject,
        htmlBody = "<p>Hi</p>",
        textBody = "Hi",
    };

    private Task<HttpResponseMessage> PostAsync(object body, string? key = MailgateFactory.KeyA)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails") { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("X-Api-Key", key);
        }

        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> GetAsync(Guid id, string? key = MailgateFactory.KeyA)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/emails/{id}");
        if (key is not null)
        {
            request.Headers.Add("X-Api-Key", key);
        }

        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task A_valid_request_is_accepted_and_queued_for_the_calling_site()
    {
        var response = await PostAsync(ValidBody());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await JsonAsync(response);
        var id = json.GetProperty("id").GetGuid();
        Assert.Equal("Queued", json.GetProperty("status").GetString());
        var message = Assert.Single(_factory.Queue.Messages);
        Assert.Equal(id, message.Id);
        Assert.Equal("site-a", message.SiteId);
        Assert.Equal("Site A", message.Email.FromName);
        Assert.Equal("reply-a@example.test", message.Email.ReplyTo);
        Assert.Equal($"/v1/emails/{id}", response.Headers.Location?.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong-key")]
    public async Task A_request_without_a_valid_key_gets_401_and_queues_nothing(string? key)
    {
        var response = await PostAsync(ValidBody(), key);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_factory.Queue.Messages);
    }

    [Fact]
    public async Task An_invalid_request_gets_400_listing_each_invalid_field_and_queues_nothing()
    {
        var response = await PostAsync(new { to = "bad", subject = "", htmlBody = (string?)null });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await JsonAsync(response)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("to", out _));
        Assert.True(errors.TryGetProperty("subject", out _));
        Assert.True(errors.TryGetProperty("body", out _));
        Assert.Empty(_factory.Queue.Messages);
    }

    // API-016: a site without a From address cannot send.
    [Fact]
    public async Task A_site_without_a_from_address_gets_400_naming_from_and_queues_nothing()
    {
        using var factory = new MailgateFactory { SiteBWithoutFromAddress = true };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails") { Content = JsonContent.Create(ValidBody()) };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyB);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await JsonAsync(response)).GetProperty("errors").TryGetProperty("from", out _));
        Assert.Empty(factory.Queue.Messages);
    }

    [Fact]
    public async Task Malformed_json_gets_400()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.Queue.Messages);
    }

    [Fact]
    public async Task A_site_can_read_the_status_of_its_own_message_but_never_its_content()
    {
        var accepted = await JsonAsync(await PostAsync(ValidBody("Secret subject")));
        var id = accepted.GetProperty("id").GetGuid();

        var response = await GetAsync(id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(id, json.GetProperty("id").GetGuid());
        Assert.Equal("Queued", json.GetProperty("status").GetString());
        Assert.Equal(0, json.GetProperty("attempts").GetInt32());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("delivery").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("deliveryDetail").ValueKind);
        Assert.DoesNotContain("user@example.test", raw);
        Assert.DoesNotContain("Secret subject", raw);
        Assert.DoesNotContain("<p>Hi</p>", raw);
    }

    [Fact]
    public async Task The_accepted_response_does_not_echo_the_message_content()
    {
        var raw = await (await PostAsync(ValidBody("Secret subject"))).Content.ReadAsStringAsync();

        Assert.DoesNotContain("user@example.test", raw);
        Assert.DoesNotContain("Secret subject", raw);
    }

    [Fact]
    public async Task Another_sites_message_and_an_unknown_id_both_get_404()
    {
        var id = (await JsonAsync(await PostAsync(ValidBody()))).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(id, MailgateFactory.KeyB)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Guid.NewGuid())).StatusCode);
    }

    [Fact]
    public async Task Status_without_a_valid_key_gets_401()
    {
        var id = (await JsonAsync(await PostAsync(ValidBody()))).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(id, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(id, "wrong")).StatusCode);
    }

    [Fact]
    public async Task A_site_over_its_per_minute_limit_gets_429_and_other_sites_are_unaffected()
    {
        var limited = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            limited.Add((await PostAsync(ValidBody(), MailgateFactory.KeyLimited)).StatusCode);
        }

        Assert.Equal(2, limited.Count(s => s == HttpStatusCode.Accepted));
        Assert.Equal(2, limited.Count(s => s == HttpStatusCode.TooManyRequests));
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(ValidBody(), MailgateFactory.KeyA)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(ValidBody(), MailgateFactory.KeyB)).StatusCode);
    }

    [Fact]
    public async Task The_status_of_a_message_follows_the_queue()
    {
        var id = (await JsonAsync(await PostAsync(ValidBody()))).GetProperty("id").GetGuid();
        _factory.Queue.Messages.Single().MarkSent("test", DateTimeOffset.UtcNow);

        var json = await JsonAsync(await GetAsync(id));

        Assert.Equal("Sent", json.GetProperty("status").GetString());
        Assert.Equal("test", json.GetProperty("provider").GetString());
        Assert.Equal(MessageStatus.Sent, _factory.Queue.Messages.Single().Status);
    }

    [Fact]
    public async Task The_status_shows_the_delivery_state_once_a_provider_has_reported_it()
    {
        var id = (await JsonAsync(await PostAsync(ValidBody()))).GetProperty("id").GetGuid();
        var message = _factory.Queue.Messages.Single();
        message.MarkSent("test", DateTimeOffset.UtcNow, "pid");
        message.ApplyDelivery(Mailgate.Core.Delivery.DeliveryState.Delivered, "250 OK", DateTimeOffset.UtcNow);

        var json = await JsonAsync(await GetAsync(id));

        Assert.Equal("Delivered", json.GetProperty("delivery").GetString());
        Assert.Equal("250 OK", json.GetProperty("deliveryDetail").GetString());
    }

    [Fact]
    public async Task A_suppressed_recipient_gets_422_with_the_reason_and_nothing_is_queued()
    {
        await _factory.Suppressions.AddAsync("user@example.test", Mailgate.Core.Suppression.SuppressionReason.Complaint, "resend", DateTimeOffset.UtcNow);

        var response = await PostAsync(ValidBody());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal("Complaint", json.GetProperty("reason").GetString());
        Assert.Empty(_factory.Queue.Messages);
    }

    private Task<HttpResponseMessage> PostWithKeyAsync(object body, string? idempotencyKey, string apiKey = MailgateFactory.KeyA)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Api-Key", apiKey);
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return _client.SendAsync(request);
    }

    [Fact]
    public async Task Repeating_a_request_with_the_same_idempotency_key_returns_the_original_message_and_queues_nothing_more()
    {
        var first = await PostWithKeyAsync(ValidBody(), "key-1");
        var again = await PostWithKeyAsync(ValidBody("Changed"), "key-1");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", Assert.Single(again.Headers.GetValues("Idempotent-Replayed")));
        Assert.Equal((await JsonAsync(first)).GetProperty("id").GetGuid(), (await JsonAsync(again)).GetProperty("id").GetGuid());
        Assert.Single(_factory.Queue.Messages);
    }

    [Fact]
    public async Task Different_keys_and_different_sites_are_separate_messages()
    {
        await PostWithKeyAsync(ValidBody(), "key-1");
        await PostWithKeyAsync(ValidBody(), "key-2");
        await PostWithKeyAsync(ValidBody(), "key-1", MailgateFactory.KeyB);

        Assert.Equal(3, _factory.Queue.Messages.Count);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("caf\u00e9")]
    public async Task An_invalid_idempotency_key_gets_400_and_queues_nothing(string key)
    {
        var response = await PostWithKeyAsync(ValidBody(), key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await JsonAsync(response)).GetProperty("errors").TryGetProperty("idempotencyKey", out _));
        Assert.Empty(_factory.Queue.Messages);
    }

    [Fact]
    public async Task An_over_long_idempotency_key_gets_400()
    {
        var response = await PostWithKeyAsync(ValidBody(), new string('k', 129));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // TPL-004, TPL-005: a template instead of a subject and bodies.
    private async Task TemplateAsync(string site = "site-a")
    {
        await _factory.Templates.AddAsync(new Mailgate.Core.Templates.MessageTemplate(
            Guid.NewGuid(), site, "welcome", "Welcome, {{name}}", "<p>Hi {{name}}, you have {{count}} new</p>", null, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task A_template_with_values_is_rendered_and_queued()
    {
        await TemplateAsync();

        var response = await PostAsync(new { to = "user@example.test", template = "welcome", values = new { name = "<Ada>", count = 3, extra = true } });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = Assert.Single(_factory.Queue.Messages);
        Assert.Equal("Welcome, <Ada>", message.Email.Subject);
        Assert.Equal("<p>Hi &lt;Ada&gt;, you have 3 new</p>", message.Email.HtmlBody);
    }

    [Fact]
    public async Task Template_mistakes_answer_400_naming_the_field()
    {
        await TemplateAsync("site-b");
        await TemplateAsync();

        var both = await PostAsync(new { to = "user@example.test", template = "welcome", subject = "Hi", values = new { name = "A", count = 1 } });
        var unknown = await PostAsync(new { to = "user@example.test", template = "reset", values = new { name = "A" } });
        var missing = await PostAsync(new { to = "user@example.test", template = "welcome", values = new { name = "A" } });
        var nested = await PostAsync(new { to = "user@example.test", template = "welcome", values = new { name = new { first = "A" }, count = 1 } });
        var loose = await PostAsync(new { to = "user@example.test", subject = "Hi", textBody = "Hi", values = new { name = "A" } });

        foreach (var (response, field) in new[] { (both, "template"), (unknown, "template"), (missing, "values"), (nested, "values"), (loose, "values") })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True((await JsonAsync(response)).GetProperty("errors").TryGetProperty(field, out _), field);
        }

        Assert.Empty(_factory.Queue.Messages);
    }

    // API-017, API-018, API-020, API-021
    [Fact]
    public async Task Several_recipients_and_files_are_queued_and_the_status_lists_recipients_without_addresses()
    {
        await _factory.Suppressions.AddAsync("copy@example.test", Core.Suppression.SuppressionReason.Complaint, null, DateTimeOffset.UnixEpoch);

        var response = await PostAsync(new
        {
            to = new[] { "user@example.test", "two@example.test" },
            cc = new[] { "copy@example.test" },
            bcc = "hidden@example.test",
            subject = "Hello",
            textBody = "Hi",
            attachments = new[] { new { filename = "report.pdf", contentType = "application/pdf", content = Convert.ToBase64String("%PDF"u8.ToArray()) } },
        });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await JsonAsync(response)).GetProperty("id").GetGuid();
        var message = _factory.Queue.Messages.Single(m => m.Id == id);
        Assert.Equal(4, message.Recipients.Count);
        Assert.Equal("report.pdf", Assert.Single(message.Email.Files).FileName);

        var statusText = await (await GetAsync(id)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("@example.test", statusText);
        var recipients = JsonDocument.Parse(statusText).RootElement.GetProperty("recipients").EnumerateArray().ToList();
        Assert.Equal(["To", "To", "Cc", "Bcc"], recipients.Select(r => r.GetProperty("kind").GetString()));
        Assert.Equal([false, false, true, false], recipients.Select(r => r.GetProperty("suppressed").GetBoolean()));
    }

    [Fact]
    public async Task Bad_recipients_and_files_are_refused_with_400_naming_the_field()
    {
        var tooMany = await PostAsync(new { to = Enumerable.Range(0, 51).Select(i => $"u{i}@example.test").ToArray(), subject = "S", textBody = "T" });
        var badFile = await PostAsync(new { to = "user@example.test", subject = "S", textBody = "T", attachments = new[] { new { filename = "run.exe", content = "QUJD" } } });
        var badShape = await PostAsync(new { to = new { address = "user@example.test" }, subject = "S", textBody = "T" });

        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.True((await JsonAsync(tooMany)).GetProperty("errors").TryGetProperty("recipients", out _));
        Assert.Equal(HttpStatusCode.BadRequest, badFile.StatusCode);
        Assert.True((await JsonAsync(badFile)).GetProperty("errors").TryGetProperty("attachments", out _));
        Assert.Equal(HttpStatusCode.BadRequest, badShape.StatusCode);
        Assert.Empty(_factory.Queue.Messages);
    }

    [Fact]
    public async Task All_to_addresses_suppressed_answers_422()
    {
        await _factory.Suppressions.AddAsync("user@example.test", Core.Suppression.SuppressionReason.HardBounce, null, DateTimeOffset.UnixEpoch);

        var response = await PostAsync(new { to = new[] { "user@example.test" }, cc = new[] { "copy@example.test" }, subject = "S", textBody = "T" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }
}
