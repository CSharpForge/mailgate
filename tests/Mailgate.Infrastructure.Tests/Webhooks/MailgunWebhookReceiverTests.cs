using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Mailgun;

namespace Mailgate.Infrastructure.Tests.Webhooks;

public class MailgunWebhookReceiverTests
{
    private const string SigningKey = "not-a-real-mailgun-webhook-signing-key";
    private const string Token = "a8ce0edb2dd8301dee6c2405235584e45aa91d1e9f979f3de0";
    private static readonly MailgunWebhookReceiver Receiver = new(SigningKey);

    private static string Sign(string timestamp, string token, string key = SigningKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(timestamp + token)));

    /// <summary>A webhook body as Mailgun sends it: the signature block next to one event.</summary>
    private static string Body(string eventData, long? timestamp = null, string? signature = null, string token = Token)
    {
        var ts = (timestamp ?? Hook.Now.ToUnixTimeSeconds()).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sig = signature ?? Sign(ts, token);
        return $$"""{"signature":{"timestamp":"{{ts}}","token":"{{token}}","signature":"{{sig}}"},"event-data":{{eventData}}}""";
    }

    private static string Event(string ev, string extra = "") =>
        $$$"""{"event":"{{{ev}}}","recipient":"user@example.test","timestamp":1731705100.375,"message":{"headers":{"message-id":"20261212101010.1.ABCDEF@mail.example.test"}}{{{extra}}}}""";

    private static WebhookOutcome Receive(string body) => Receiver.Receive(Hook.Request(body));

    [Fact]
    public void The_provider_name_is_mailgun()
    {
        Assert.Equal("mailgun", Receiver.Provider);
    }

    [Fact]
    public void A_correct_signature_is_accepted_in_either_letter_case()
    {
        var ts = Hook.Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

        Assert.IsType<WebhookOutcome.Events>(Receive(Body(Event("delivered"))));
        Assert.IsType<WebhookOutcome.Events>(Receive(Body(Event("delivered"), signature: Sign(ts, Token).ToUpperInvariant())));
    }

    [Fact]
    public void A_wrong_missing_or_foreign_signature_is_unauthorized()
    {
        var ts = Hook.Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(Body(Event("delivered"), signature: Sign(ts, Token, "another-key"))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(Body(Event("delivered"), signature: "")));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(Body(Event("delivered"), signature: "zz")));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive($$"""{"event-data":{{Event("delivered")}}}"""));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive($$"""{"signature":{"timestamp":"{{ts}}","signature":"{{Sign(ts, "")}}"},"event-data":{{Event("delivered")}}}"""));
    }

    [Fact]
    public void A_signature_over_a_different_token_is_unauthorized()
    {
        var ts = Hook.Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(Body(Event("delivered"), signature: Sign(ts, "other-token"))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("42")]
    public void A_body_without_a_readable_signature_is_unauthorized(string body)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(body));
    }

    [Theory]
    [InlineData(-24 * 3600 + 60, true)]
    [InlineData(-24 * 3600 - 60, false)]
    [InlineData(4 * 60, true)]
    [InlineData(6 * 60, false)]
    public void The_timestamp_may_be_up_to_a_day_old_and_at_most_five_minutes_ahead(int offsetSeconds, bool accepted)
    {
        var outcome = Receive(Body(Event("delivered"), timestamp: Hook.Now.ToUnixTimeSeconds() + offsetSeconds));

        Assert.Equal(accepted, outcome is WebhookOutcome.Events);
        Assert.Equal(!accepted, outcome is WebhookOutcome.Unauthorized);
    }

    [Theory]
    [InlineData("delivered", "", DeliveryEventKind.Delivered)]
    [InlineData("failed", ""","severity":"permanent" """, DeliveryEventKind.HardBounce)]
    [InlineData("failed", ""","severity":"temporary" """, DeliveryEventKind.SoftBounce)]
    [InlineData("failed", "", DeliveryEventKind.SoftBounce)]
    [InlineData("permanent_fail", "", DeliveryEventKind.HardBounce)]
    [InlineData("temporary_fail", "", DeliveryEventKind.SoftBounce)]
    [InlineData("complained", "", DeliveryEventKind.Complaint)]
    [InlineData("unsubscribed", "", DeliveryEventKind.Unsubscribed)]
    [InlineData("rejected", "", DeliveryEventKind.Blocked)]
    public void Events_are_mapped_to_mailgate_kinds(string mailgunEvent, string extra, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receive(Body(Event(mailgunEvent, extra))));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("mailgun", item.Provider);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("opened")]
    [InlineData("clicked")]
    [InlineData("stored")]
    [InlineData("something_new")]
    public void Other_events_are_ignored_but_still_accepted(string mailgunEvent)
    {
        Assert.Empty(Hook.EventsOf(Receive(Body(Event(mailgunEvent)))));
    }

    [Fact]
    public void Recipient_message_id_detail_and_time_are_read_from_the_event_data()
    {
        var extra = ""","severity":"permanent","reason":"bounce","delivery-status":{"code":550,"message":"5.1.1 mailbox does not exist","description":"other"}""";

        var item = Hook.Single(Receive(Body(Event("failed", extra))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("20261212101010.1.ABCDEF@mail.example.test", item.ProviderMessageId);
        Assert.Equal("5.1.1 mailbox does not exist", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1731705100375), item.OccurredAt);
    }

    [Theory]
    [InlineData(""","delivery-status":{"message":"","description":"Not delivering to previously bounced address"},"reason":"suppress-bounce" """, "Not delivering to previously bounced address")]
    [InlineData(""","reason":"suppress-bounce" """, "suppress-bounce")]
    public void The_detail_falls_back_to_the_description_and_then_the_reason(string extra, string expected)
    {
        Assert.Equal(expected, Hook.Single(Receive(Body(Event("failed", ""","severity":"permanent" """ + extra)))).Detail);
    }

    [Fact]
    public void A_message_id_in_angle_brackets_is_stored_without_them_and_missing_fields_are_null()
    {
        var withBrackets = Hook.Single(Receive(Body("""{"event":"delivered","message":{"headers":{"message-id":"<abc@mail.example.test>"}}}""")));
        var bare = Hook.Single(Receive(Body("""{"event":"delivered"}""")));

        Assert.Equal("abc@mail.example.test", withBrackets.ProviderMessageId);
        Assert.Null(bare.Email);
        Assert.Null(bare.ProviderMessageId);
        Assert.Null(bare.Detail);
        Assert.Null(bare.OccurredAt);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("[]")]
    public void A_signed_body_without_an_event_object_is_malformed(string eventData)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receive(Body(eventData)));
        Assert.IsType<WebhookOutcome.Malformed>(Receive(Body("{}").Replace(""","event-data":{}""", "")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Refuses_to_be_built_without_a_signing_key(string key)
    {
        var error = Assert.Throws<ArgumentException>(() => new MailgunWebhookReceiver(key));

        Assert.Contains("Mailgate:Webhooks:Mailgun:SigningKey", error.Message);
    }
}
