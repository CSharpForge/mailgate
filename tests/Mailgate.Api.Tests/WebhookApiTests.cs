using System.Net;
using System.Net.Http.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Core.Suppression;

namespace Mailgate.Api.Tests;

public class WebhookApiTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string provider, string body, params (string, string)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/{provider}")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        return await client.SendAsync(request);
    }

    private static QueuedMessage AddSentMessage(MailgateFactory factory, string providerId = "pid-1", string to = "user@example.test")
    {
        var message = QueuedMessage.Create("site-a", new OutgoingEmail(to, "Site A", null, "Hi", null, "Hi"), Now);
        message.MarkSent("test", Now, providerId);
        factory.Queue.Messages.Add(message);
        return message;
    }

    [Fact]
    public async Task An_unknown_provider_and_a_provider_without_a_receiver_get_404()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, "nope", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, "brevo", "{}")).StatusCode);
    }

    [Fact]
    public async Task A_request_that_fails_verification_gets_401_and_changes_nothing()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();
        var message = AddSentMessage(factory);

        var response = await PostAsync(client, "test", """{"kind":"HardBounce","id":"pid-1","email":"user@example.test"}""", ("X-Test-Secret", "wrong"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(message.Delivery);
        Assert.Null(await factory.Suppressions.FindAsync("user@example.test"));
    }

    [Fact]
    public async Task A_verified_request_with_an_unreadable_body_gets_400()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();

        var response = await PostAsync(client, "test", "{ not json", ("X-Test-Secret", "ok"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_verified_request_with_only_ignored_events_gets_200_and_changes_nothing()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();
        var message = AddSentMessage(factory);

        var response = await PostAsync(client, "test", """{"kind":"ignore"}""", ("X-Test-Secret", "ok"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(message.Delivery);
    }

    [Fact]
    public async Task A_verified_event_updates_the_message_and_a_hard_bounce_suppresses_the_address()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();
        var message = AddSentMessage(factory);

        var response = await PostAsync(client, "test", """{"kind":"HardBounce","id":"pid-1","email":"user@example.test"}""", ("X-Test-Secret", "ok"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(DeliveryState.HardBounced, message.Delivery);
        var entry = await factory.Suppressions.FindAsync("user@example.test");
        Assert.Equal(SuppressionReason.HardBounce, entry?.Reason);
        Assert.Equal("test", entry?.Source);
    }

    [Fact]
    public async Task A_suppressed_address_is_then_refused_by_the_send_api()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();
        await PostAsync(client, "test", """{"kind":"Complaint","id":"unknown","email":"user@example.test"}""", ("X-Test-Secret", "ok"));

        var send = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "USER@example.test", subject = "Hi", textBody = "Hi" }),
        };
        send.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
        var response = await client.SendAsync(send);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(factory.Queue.Messages);
    }

    [Fact]
    public async Task When_the_database_fails_the_request_gets_a_server_error_so_the_provider_retries()
    {
        using var factory = new MailgateFactory { DeliveryStoreFails = true };
        using var client = factory.CreateClient();
        AddSentMessage(factory);

        var response = await PostAsync(client, "test", """{"kind":"Delivered","id":"pid-1","email":"user@example.test"}""", ("X-Test-Secret", "ok"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task The_real_brevo_receiver_is_wired_when_brevo_is_set_up_with_a_webhook_secret()
    {
        using var factory = new MailgateFactory();
        await factory.ProviderStore.AddAsync(new Mailgate.Core.Providers.ProviderSettings(
            "brevo",
            new Mailgate.Core.Rotation.QuotaPolicy(300, Mailgate.Core.Rotation.QuotaWindow.Daily),
            new Dictionary<string, string> { ["ApiKey"] = "not-a-real-key-for-tests" },
            "not-a-real-webhook-secret"));
        using var client = factory.CreateClient();

        var rejected = await PostAsync(client, "brevo", """{"event":"hard_bounce","email":"gone@example.test"}""", ("X-Webhook-Token", "wrong"));
        var accepted = await PostAsync(
            client,
            "brevo",
            """{"event":"hard_bounce","email":"Gone@Example.test","message-id":"<unknown@relay>","ts_event":1731705100}""",
            ("X-Webhook-Token", "not-a-real-webhook-secret"));

        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(SuppressionReason.HardBounce, (await factory.Suppressions.FindAsync("gone@example.test"))?.Reason);
    }

    [Fact]
    public async Task A_provider_set_up_without_a_webhook_secret_or_whose_secrets_cannot_be_read_has_no_webhook_endpoint()
    {
        using var factory = new MailgateFactory();
        await factory.ProviderStore.AddAsync(new Mailgate.Core.Providers.ProviderSettings(
            "brevo",
            new Mailgate.Core.Rotation.QuotaPolicy(300, Mailgate.Core.Rotation.QuotaWindow.Daily),
            new Dictionary<string, string> { ["ApiKey"] = "not-a-real-key-for-tests" },
            null));
        factory.ProviderStore.Unreadable.Add("test");
        using var client = factory.CreateClient();

        var brevo = await PostAsync(client, "brevo", """{"event":"delivered"}""", ("X-Webhook-Token", "anything"));
        var test = await PostAsync(client, "test", """{"kind":"Delivered","id":"pid-1"}""", ("X-Test-Secret", "ok"));

        Assert.Equal(HttpStatusCode.NotFound, brevo.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, test.StatusCode);
    }
}
