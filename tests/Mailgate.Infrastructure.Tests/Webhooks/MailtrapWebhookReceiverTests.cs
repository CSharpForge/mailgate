using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Mailtrap;

namespace Mailgate.Infrastructure.Tests.Webhooks;

public class MailtrapWebhookReceiverTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private static readonly MailtrapWebhookReceiver Receiver = new(Secret);

    private static string Sign(string body, string secret = Secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    private static WebhookRequest Signed(string body, string? signature = null) =>
        Hook.Request(body, new Dictionary<string, string> { ["Mailtrap-Signature"] = signature ?? Sign(body) });

    private static string Ev(string ev, string extra = "") =>
        $$"""{"event":"{{ev}}","message_id":"1df37d17-0286-4d8b-8edf-bc4ec5be86e6","email":"receiver@example.test","event_id":"e1","timestamp":1731705100,"sending_stream":"transactional"{{extra}}}""";

    [Fact]
    public void The_provider_name_is_mailtrap()
    {
        Assert.Equal("mailtrap", Receiver.Provider);
    }

    [Fact]
    public void A_correct_signature_in_any_letter_case_is_accepted()
    {
        var body = $$"""{"events":[{{Ev("delivery")}}]}""";

        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Signed(body)));
        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Signed(body, Sign(body).ToUpperInvariant())));
    }

    [Fact]
    public void A_missing_wrong_or_tampered_signature_is_unauthorized()
    {
        var body = $$"""{"events":[{{Ev("delivery")}}]}""";

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, Sign(body, "another-secret"))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, "not-hex")));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body + " ", new Dictionary<string, string> { ["Mailtrap-Signature"] = Sign(body) })));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, "")));
    }

    [Theory]
    [InlineData("delivery", DeliveryEventKind.Delivered)]
    [InlineData("soft bounce", DeliveryEventKind.SoftBounce)]
    [InlineData("soft_bounce", DeliveryEventKind.SoftBounce)]
    [InlineData("bounce", DeliveryEventKind.HardBounce)]
    [InlineData("spam", DeliveryEventKind.Complaint)]
    [InlineData("spam_complaint", DeliveryEventKind.Complaint)]
    [InlineData("unsubscribe", DeliveryEventKind.Unsubscribed)]
    [InlineData("reject", DeliveryEventKind.Blocked)]
    public void Events_are_mapped_to_mailgate_kinds(string mailtrapEvent, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed($$"""{"events":[{{Ev(mailtrapEvent)}}]}""")));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("mailtrap", item.Provider);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("click")]
    [InlineData("suspension")]
    [InlineData("whatever")]
    public void Other_events_are_ignored_but_still_accepted(string mailtrapEvent)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed($$"""{"events":[{{Ev(mailtrapEvent)}}]}"""))));
    }

    [Fact]
    public void Recipient_message_id_detail_and_time_are_read_from_the_fields()
    {
        var item = Hook.Single(Receiver.Receive(Signed("{\"events\":[" + Ev("bounce", ",\"response\":\"550 no such user\",\"response_code\":550") + "]}")));

        Assert.Equal("receiver@example.test", item.Email);
        Assert.Equal("1df37d17-0286-4d8b-8edf-bc4ec5be86e6", item.ProviderMessageId);
        Assert.Equal("550 no such user", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705100), item.OccurredAt);
    }

    [Fact]
    public void The_reason_is_used_when_there_is_no_response()
    {
        var item = Hook.Single(Receiver.Receive(Signed("{\"events\":[" + Ev("reject", ",\"reason\":\"Recipient in suppression list\"") + "]}")));

        Assert.Equal("Recipient in suppression list", item.Detail);
    }

    [Fact]
    public void A_single_event_object_is_accepted()
    {
        Assert.Equal(DeliveryEventKind.Delivered, Hook.Single(Receiver.Receive(Signed(Ev("delivery")))).Kind);
    }

    [Fact]
    public void JSON_Lines_are_accepted_with_blank_lines_skipped()
    {
        var body = Ev("delivery") + "\n\n" + Ev("open") + "\n" + Ev("bounce") + "\n";

        var items = Hook.EventsOf(Receiver.Receive(Signed(body)));

        Assert.Equal([DeliveryEventKind.Delivered, DeliveryEventKind.HardBounce], items.Select(i => i.Kind).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"events\":5}")]
    [InlineData("12")]
    public void A_signed_body_that_is_not_events_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Signed(body)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Refuses_to_be_built_without_a_signing_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new MailtrapWebhookReceiver(secret));

        Assert.Contains("Mailgate:Webhooks:Mailtrap:SigningSecret", error.Message);
    }
}
