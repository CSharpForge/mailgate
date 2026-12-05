using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Brevo;

namespace Mailgate.Infrastructure.Tests.Webhooks;

public class BrevoWebhookReceiverTests
{
    private const string Secret = "not-a-real-brevo-webhook-secret";
    private static readonly BrevoWebhookReceiver Receiver = new(Secret);

    private static string Body(string ev, string extra = "") =>
        $$"""{"event":"{{ev}}","email":"user@example.test","message-id":"<abc@relay.test>","ts":1731705000,"ts_event":1731705100{{extra}}}""";

    private static Dictionary<string, string> Token(string value = Secret) => new() { ["X-Webhook-Token"] = value };

    [Fact]
    public void The_provider_name_is_brevo()
    {
        Assert.Equal("brevo", Receiver.Provider);
    }

    [Theory]
    [InlineData("X-Webhook-Token", Secret)]
    [InlineData("x-webhook-token", Secret)]
    [InlineData("Authorization", "Bearer " + Secret)]
    public void The_shared_secret_is_accepted_in_a_header_or_as_a_bearer_token(string header, string value)
    {
        var outcome = Receiver.Receive(Hook.Request(Body("delivered"), new Dictionary<string, string> { [header] = value }));

        Assert.IsType<WebhookOutcome.Events>(outcome);
    }

    [Fact]
    public void The_shared_secret_is_accepted_as_the_password_of_basic_authentication()
    {
        var outcome = Receiver.Receive(Hook.Request(Body("delivered"), new Dictionary<string, string> { ["Authorization"] = Hook.Basic("any-user", Secret) }));

        Assert.IsType<WebhookOutcome.Events>(outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong")]
    [InlineData("not-a-real-brevo-webhook-secret-and-more")]
    public void A_missing_or_wrong_secret_is_unauthorized(string? value)
    {
        var headers = value is null ? new Dictionary<string, string>() : Token(value);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Body("delivered"), headers)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Body("delivered"), value is null ? null : new Dictionary<string, string> { ["Authorization"] = "Bearer " + value })));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Body("delivered"), new Dictionary<string, string> { ["Authorization"] = Hook.Basic("u", value ?? "") })));
    }

    [Theory]
    [InlineData("delivered", DeliveryEventKind.Delivered)]
    [InlineData("deferred", DeliveryEventKind.Deferred)]
    [InlineData("soft_bounce", DeliveryEventKind.SoftBounce)]
    [InlineData("hard_bounce", DeliveryEventKind.HardBounce)]
    [InlineData("invalid_email", DeliveryEventKind.InvalidAddress)]
    [InlineData("blocked", DeliveryEventKind.Blocked)]
    [InlineData("spam", DeliveryEventKind.Complaint)]
    [InlineData("unsubscribed", DeliveryEventKind.Unsubscribed)]
    public void Events_are_mapped_to_mailgate_kinds(string brevoEvent, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request(Body(brevoEvent), Token())));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("brevo", item.Provider);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("click")]
    [InlineData("opened")]
    [InlineData("unique_opened")]
    [InlineData("proxy_open")]
    [InlineData("error")]
    [InlineData("something_new")]
    public void Other_events_are_ignored_but_still_accepted(string brevoEvent)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Hook.Request(Body(brevoEvent), Token()))));
    }

    [Fact]
    public void Recipient_message_id_reason_and_time_are_read_from_the_documented_fields()
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request(Body("hard_bounce", ""","reason":"mailbox does not exist" """), Token())));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("abc@relay.test", item.ProviderMessageId);
        Assert.Equal("mailbox does not exist", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705100), item.OccurredAt);
    }

    [Fact]
    public void The_time_falls_back_to_ts_and_missing_fields_are_null()
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request("""{"event":"delivered","ts":1731705000}""", Token())));

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705000), item.OccurredAt);
        Assert.Null(item.Email);
        Assert.Null(item.ProviderMessageId);
        Assert.Null(item.Detail);
    }

    [Fact]
    public void An_array_of_events_is_accepted()
    {
        var body = $"[{Body("delivered")},{Body("hard_bounce")},{Body("click")}]";

        var items = Hook.EventsOf(Receiver.Receive(Hook.Request(body, Token())));

        Assert.Equal([DeliveryEventKind.Delivered, DeliveryEventKind.HardBounce], items.Select(i => i.Kind).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    public void A_body_that_is_not_an_event_or_a_list_of_events_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Hook.Request(body, Token())));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Refuses_to_be_built_without_a_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new BrevoWebhookReceiver(secret));

        Assert.Contains("Mailgate:Webhooks:Brevo:Secret", error.Message);
    }
}
