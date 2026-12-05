using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Mailjet;

namespace Mailgate.Infrastructure.Tests.Webhooks;

public class MailjetWebhookReceiverTests
{
    private const string Secret = "not-a-real-mailjet-webhook-secret";
    private static readonly MailjetWebhookReceiver Receiver = new(Secret);

    private static Dictionary<string, string> Basic(string password = Secret) => new() { ["Authorization"] = Hook.Basic("mailgate", password) };

    private static string Body(string ev, string extra = "") =>
        $$"""{"event":"{{ev}}","time":1731705100,"MessageID":19421777835146490,"email":"user@example.test"{{extra}}}""";

    [Fact]
    public void The_provider_name_is_mailjet()
    {
        Assert.Equal("mailjet", Receiver.Provider);
    }

    [Fact]
    public void Basic_authentication_with_the_secret_as_password_is_accepted_whatever_the_user_name()
    {
        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Hook.Request(Body("sent"), Basic())));
        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Hook.Request(Body("sent"), new Dictionary<string, string> { ["Authorization"] = Hook.Basic("someone-else", Secret) })));
    }

    [Theory]
    [InlineData("X-Webhook-Token", Secret)]
    [InlineData("Authorization", "Bearer " + Secret)]
    public void The_other_two_secret_forms_are_accepted_too(string header, string value)
    {
        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Hook.Request(Body("sent"), new Dictionary<string, string> { [header] = value })));
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData("")]
    public void A_wrong_secret_or_none_is_unauthorized(string password)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Body("sent"), Basic(password))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Body("sent"))));
    }

    [Theory]
    [InlineData("sent", "", DeliveryEventKind.Delivered)]
    [InlineData("bounce", ",\"hard_bounce\":true", DeliveryEventKind.HardBounce)]
    [InlineData("bounce", ",\"hard_bounce\":false", DeliveryEventKind.SoftBounce)]
    [InlineData("bounce", "", DeliveryEventKind.SoftBounce)]
    [InlineData("blocked", "", DeliveryEventKind.Blocked)]
    [InlineData("spam", "", DeliveryEventKind.Complaint)]
    [InlineData("unsub", "", DeliveryEventKind.Unsubscribed)]
    public void Events_are_mapped_to_mailgate_kinds(string mailjetEvent, string extra, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request(Body(mailjetEvent, extra), Basic())));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("mailjet", item.Provider);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("click")]
    [InlineData("unknown")]
    public void Other_events_are_ignored_but_still_accepted(string mailjetEvent)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Hook.Request(Body(mailjetEvent), Basic()))));
    }

    [Fact]
    public void Recipient_message_id_error_and_time_are_read_from_the_fields()
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request(
            Body("bounce", ",\"hard_bounce\":true,\"error_related_to\":\"recipient\",\"error\":\"user unknown\""), Basic())));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("19421777835146490", item.ProviderMessageId);
        Assert.Equal("recipient: user unknown", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705100), item.OccurredAt);
    }

    [Fact]
    public void The_message_id_may_also_be_a_string()
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request("""{"event":"sent","MessageID":"abc","email":"u@example.test"}""", Basic())));

        Assert.Equal("abc", item.ProviderMessageId);
    }

    [Fact]
    public void An_array_of_events_is_accepted()
    {
        var items = Hook.EventsOf(Receiver.Receive(Hook.Request($"[{Body("sent")},{Body("open")},{Body("spam")}]", Basic())));

        Assert.Equal([DeliveryEventKind.Delivered, DeliveryEventKind.Complaint], items.Select(i => i.Kind).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("7")]
    public void A_body_that_is_not_an_event_or_a_list_of_events_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Hook.Request(body, Basic())));
    }

    [Fact]
    public void Refuses_to_be_built_without_a_secret()
    {
        var error = Assert.Throws<ArgumentException>(() => new MailjetWebhookReceiver(" "));

        Assert.Contains("Mailgate:Webhooks:Mailjet:Secret", error.Message);
    }
}
