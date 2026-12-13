using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Postmark;

namespace Mailgate.Infrastructure.Tests.Webhooks;

/// <summary>HOK-120 to HOK-123 (docs/specs/webhooks.md).</summary>
public class PostmarkWebhookReceiverTests
{
    private const string Secret = "not-a-real-postmark-webhook-secret";
    private static readonly PostmarkWebhookReceiver Receiver = new(Secret);

    private static Dictionary<string, string> Basic(string password = Secret) => new() { ["Authorization"] = Hook.Basic("mailgate", password) };

    private static WebhookRequest Authed(string body) => Hook.Request(body, Basic());

    private static string Bounce(string type) =>
        $$"""{"RecordType":"Bounce","MessageStream":"outbound","ID":4323372036854775807,"Type":"{{type}}","TypeCode":1,"Name":"Hard bounce","MessageID":"883953f4-6105-42a2-a16a-77a8eac79483","Description":"The server was unable to deliver your message","Details":"550 no such user","Email":"user@example.test","From":"no-reply@mail.example.test","BouncedAt":"2026-12-08T15:52:32Z","Inactive":true,"CanActivate":true}""";

    [Fact]
    public void The_provider_name_is_postmark()
    {
        Assert.Equal("postmark", Receiver.Provider);
    }

    [Fact]
    public void The_secret_is_accepted_as_the_basic_password_a_bearer_token_or_the_token_header()
    {
        foreach (var headers in new[]
        {
            Basic(),
            new Dictionary<string, string> { ["Authorization"] = "Bearer " + Secret },
            new Dictionary<string, string> { ["X-Webhook-Token"] = Secret },
        })
        {
            Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Hook.Request(Bounce("HardBounce"), headers)));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong")]
    public void A_missing_or_wrong_secret_is_unauthorized(string? password)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Bounce("HardBounce"), password is null ? null : Basic(password))));
    }

    [Theory]
    [InlineData("HardBounce", DeliveryEventKind.HardBounce)]
    [InlineData("BadEmailAddress", DeliveryEventKind.InvalidAddress)]
    [InlineData("SoftBounce", DeliveryEventKind.SoftBounce)]
    [InlineData("Transient", DeliveryEventKind.SoftBounce)]
    [InlineData("DnsError", DeliveryEventKind.SoftBounce)]
    [InlineData("Blocked", DeliveryEventKind.Blocked)]
    [InlineData("ManuallyDeactivated", DeliveryEventKind.Blocked)]
    [InlineData("DMARCPolicy", DeliveryEventKind.Blocked)]
    [InlineData("Unsubscribe", DeliveryEventKind.Unsubscribed)]
    public void Bounce_types_are_mapped_to_mailgate_kinds(string type, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Authed(Bounce(type))));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("postmark", item.Provider);
    }

    [Theory]
    [InlineData("AutoResponder")]
    [InlineData("SpamNotification")]
    [InlineData("Unknown")]
    [InlineData("Subscribe")]
    public void Other_bounce_types_are_ignored(string type)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Authed(Bounce(type)))));
    }

    [Fact]
    public void A_bounce_reads_recipient_message_id_detail_and_time()
    {
        var item = Hook.Single(Receiver.Receive(Authed(Bounce("HardBounce"))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("883953f4-6105-42a2-a16a-77a8eac79483", item.ProviderMessageId);
        Assert.Equal("550 no such user", item.Detail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T15:52:32Z"), item.OccurredAt);
    }

    [Fact]
    public void A_spam_complaint_is_a_complaint()
    {
        var body = """{"RecordType":"SpamComplaint","Type":"SpamComplaint","TypeCode":100001,"MessageID":"m1","Email":"user@example.test","BouncedAt":"2026-12-08T15:52:32Z","Details":"Test spam complaint details"}""";

        var item = Hook.Single(Receiver.Receive(Authed(body)));

        Assert.Equal(DeliveryEventKind.Complaint, item.Kind);
        Assert.Equal("user@example.test", item.Email);
    }

    [Fact]
    public void A_delivery_reads_the_recipient_field_and_delivered_at()
    {
        var body = """{"RecordType":"Delivery","MessageStream":"outbound","MessageID":"m2","Recipient":"user@example.test","DeliveredAt":"2026-12-08T15:52:32Z","Details":"250 OK"}""";

        var item = Hook.Single(Receiver.Receive(Authed(body)));

        Assert.Equal(DeliveryEventKind.Delivered, item.Kind);
        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("m2", item.ProviderMessageId);
        Assert.Equal("250 OK", item.Detail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T15:52:32Z"), item.OccurredAt);
    }

    [Theory]
    [InlineData(true, "ManualSuppression", true)]
    [InlineData(true, "HardBounce", false)]
    [InlineData(true, "SpamComplaint", false)]
    [InlineData(false, null, false)]
    public void A_subscription_change_is_an_unsubscribe_only_for_a_manual_suppression(bool suppress, string? reason, bool unsubscribed)
    {
        var reasonJson = reason is null ? "null" : $"\"{reason}\"";
        var body = $$"""{"RecordType":"SubscriptionChange","MessageID":"m3","Recipient":"user@example.test","ChangedAt":"2026-12-08T15:52:32Z","Origin":"Recipient","SuppressSending":{{(suppress ? "true" : "false")}},"SuppressionReason":{{reasonJson}}}""";

        var events = Hook.EventsOf(Receiver.Receive(Authed(body)));

        Assert.Equal(unsubscribed, events.Count == 1 && events[0].Kind == DeliveryEventKind.Unsubscribed);
        Assert.Equal(unsubscribed ? 1 : 0, events.Count);
    }

    [Theory]
    [InlineData("""{"RecordType":"Open","MessageID":"m4","Recipient":"user@example.test"}""")]
    [InlineData("""{"RecordType":"Click","MessageID":"m5","Recipient":"user@example.test"}""")]
    public void Opens_and_clicks_are_ignored(string body)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Authed(body))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    public void An_authenticated_body_that_is_not_an_event_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Authed(body)));
    }

    [Fact]
    public void Refuses_to_be_built_without_a_secret()
    {
        Assert.Contains("Postmark webhook secret", Assert.Throws<ArgumentException>(() => new PostmarkWebhookReceiver(" ")).Message);
    }
}
