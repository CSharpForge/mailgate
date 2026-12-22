using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.AhaSend;

namespace Mailgate.Infrastructure.Tests.Webhooks;

/// <summary>HOK-100 to HOK-104 (docs/specs/webhooks.md).</summary>
public class AhaSendWebhookReceiverTests
{
    // Computed with Python's hmac module from AhaSend's documented scheme: the key is the secret's own UTF-8 bytes
    // (prefix included, not base64-decoded), the message is "{webhook-id}.{webhook-timestamp}.{body}", the result base64.
    private const string VectorSecret = "aha-whsec-vector-secret-for-tests-only";
    private const string VectorId = "wh_1234567890abcdef";
    private const string VectorTimestamp = "1731705121";
    private const string VectorBody = """{"type":"message.delivered","timestamp":"2024-11-15T21:12:01.123456789Z","data":{"recipient":"user@example.test","id":"8a3c1a8e-1111-4222-8333-944455556666"}}""";
    private const string VectorSignature = "v1,Xrb5ublMpFhq8F1iMZOffk/HvOuvdHjLl7LhnKSFA24=";

    private const string Secret = "aha-whsec-not-a-real-secret-for-tests";
    private static readonly AhaSendWebhookReceiver Receiver = new(Secret);

    private static string Sign(string id, string timestamp, string body, string secret = Secret) =>
        "v1," + Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));

    private static WebhookRequest Signed(string body, string id = "wh_1", DateTimeOffset? timestamp = null, string? signature = null)
    {
        var ts = (timestamp ?? Hook.Now).ToUnixTimeSeconds().ToString();
        return Hook.Request(
            body,
            new Dictionary<string, string> { ["webhook-id"] = id, ["webhook-timestamp"] = ts, ["webhook-signature"] = signature ?? Sign(id, ts, body) },
            Hook.Now);
    }

    private static string Event(string type = "message.delivered", string extra = "") =>
        $$$"""{"type":"{{{type}}}","webhook_id":"0f0e0d0c-0000-4000-8000-000000000000","timestamp":"2026-12-08T15:52:32.123456789Z","data":{"account_id":"a1","event":"on_x","from":"no-reply@mail.example.test","recipient":"user@example.test","subject":"Hi","message_id_header":"<x@mail.example.test>","id":"8a3c1a8e-1111-4222-8333-944455556666"{{{extra}}}}}""";

    [Fact]
    public void The_provider_name_is_ahasend()
    {
        Assert.Equal("ahasend", Receiver.Provider);
    }

    [Fact]
    public void The_independently_computed_vector_is_accepted()
    {
        var receiver = new AhaSendWebhookReceiver(VectorSecret);
        var request = Hook.Request(
            VectorBody,
            new Dictionary<string, string> { ["webhook-id"] = VectorId, ["webhook-timestamp"] = VectorTimestamp, ["webhook-signature"] = VectorSignature },
            DateTimeOffset.FromUnixTimeSeconds(1731705121));

        Assert.Equal(DeliveryEventKind.Delivered, Hook.Single(receiver.Receive(request)).Kind);
    }

    [Fact]
    public void One_valid_signature_among_several_is_enough()
    {
        var body = Event();
        var good = Sign("wh_1", Hook.Now.ToUnixTimeSeconds().ToString(), body);

        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Signed(body, signature: $"v1,AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA= v2,whatever {good}")));
    }

    [Fact]
    public void A_tampered_body_a_wrong_id_a_wrong_secret_or_a_missing_header_is_unauthorized()
    {
        var body = Event();
        var request = Signed(body);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body + " ", request.Headers, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body, new Dictionary<string, string>(request.Headers) { ["webhook-id"] = "wh_other" }, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, signature: Sign("wh_1", Hook.Now.ToUnixTimeSeconds().ToString(), body, VectorSecret))));
        foreach (var missing in new[] { "webhook-id", "webhook-timestamp", "webhook-signature" })
        {
            var headers = new Dictionary<string, string>(request.Headers);
            headers.Remove(missing);
            Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body, headers, Hook.Now)));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1,")]
    [InlineData("v1,not base64!")]
    [InlineData("garbage")]
    public void A_malformed_signature_header_is_unauthorized(string header)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(Event(), signature: header)));
    }

    [Theory]
    [InlineData(-299, true)]
    [InlineData(299, true)]
    [InlineData(-301, false)]
    [InlineData(301, false)]
    public void The_timestamp_must_be_within_five_minutes_either_way(int secondsFromNow, bool accepted)
    {
        var outcome = Receiver.Receive(Signed(Event(), timestamp: Hook.Now.AddSeconds(secondsFromNow)));

        Assert.Equal(accepted, outcome is WebhookOutcome.Events);
    }

    [Theory]
    [InlineData("message.delivered", DeliveryEventKind.Delivered)]
    [InlineData("message.transient_error", DeliveryEventKind.Deferred)]
    [InlineData("message.bounced", DeliveryEventKind.HardBounce)]
    [InlineData("message.failed", DeliveryEventKind.SoftBounce)]
    [InlineData("message.suppressed", DeliveryEventKind.Blocked)]
    [InlineData("message.complained", DeliveryEventKind.Complaint)]
    [InlineData("message.unsubscribed", DeliveryEventKind.Unsubscribed)]
    public void Events_are_mapped_to_mailgate_kinds(string type, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed(Event(type))));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("ahasend", item.Provider);
    }

    [Theory]
    [InlineData("message.reception")]
    [InlineData("message.opened")]
    [InlineData("message.clicked")]
    [InlineData("suppression.deleted")]
    [InlineData("domain.dns_error")]
    [InlineData("contact.updated")]
    public void Other_types_are_ignored_but_still_accepted(string type)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed(Event(type)))));
    }

    private static string Suppression(string origin, string reason, string type = "suppression.created") =>
        $$$"""{"type":"{{{type}}}","webhook_id":"0f0e0d0c-0000-4000-8000-000000000000","timestamp":"2026-12-08T15:52:32.123456789Z","data":{"account_id":"a1","origin":"{{{origin}}}","recipient":"user@example.test","created_at":"2026-12-08T15:52:32.123456789Z","expires_at":"2036-12-08T15:52:32.123456789Z","reason":"{{{reason}}}","sending_domain":"mail.example.test"}}""";

    // HOK-104: how AhaSend reports a complaint about, or an unsubscribe from, a transactional email. It names no message.
    [Theory]
    [InlineData("FBL Complaint Report", DeliveryEventKind.Complaint)]
    [InlineData("fbl complaint report", DeliveryEventKind.Complaint)]
    [InlineData("Unsubscribed", DeliveryEventKind.Unsubscribed)]
    [InlineData("a reason AhaSend adds later", DeliveryEventKind.Unsubscribed)]
    public void A_suppression_the_recipient_caused_is_a_complaint_or_an_unsubscribe(string reason, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed(Suppression("recipient", reason))));

        Assert.Equal((expected, "user@example.test"), (item.Kind, item.Email));
        Assert.Null(item.ProviderMessageId);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T15:52:32.123456789Z", System.Globalization.CultureInfo.InvariantCulture), item.OccurredAt);
    }

    // HOK-104: a bounce has its own event, AhaSend's own blocks expire, and the reason of an entry added by hand is free text.
    [Theory]
    [InlineData("system", "Invalid Recipient")]
    [InlineData("api", "Unsubscribed")]
    [InlineData("dashboard", "FBL Complaint Report")]
    [InlineData("", "Unsubscribed")]
    public void A_suppression_with_another_origin_is_ignored(string origin, string reason) =>
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed(Suppression(origin, reason)))));

    [Fact]
    public void Recipient_id_detail_and_time_are_read_from_the_fields()
    {
        var extra = ""","delivery_attempt":{"smtp_code":550,"enhanced_status_code":"5.1.1","response":"550 5.1.1 no such user","classification":"bounce"}""";
        var item = Hook.Single(Receiver.Receive(Signed(Event("message.bounced", extra))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("8a3c1a8e-1111-4222-8333-944455556666", item.ProviderMessageId);
        Assert.Equal("550 5.1.1 no such user", item.Detail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T15:52:32.123456789Z", System.Globalization.CultureInfo.InvariantCulture), item.OccurredAt);
    }

    [Fact]
    public void Without_a_delivery_attempt_the_reason_is_the_detail()
    {
        var item = Hook.Single(Receiver.Receive(Signed(Event("message.suppressed", ""","reason":"Invalid Recipient" """))));

        Assert.Equal("Invalid Recipient", item.Detail);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void A_signed_body_that_is_not_an_event_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Signed(body)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("whsec_abc")]
    [InlineData("aha-whsec-")]
    public void Refuses_to_be_built_without_a_valid_webhook_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new AhaSendWebhookReceiver(secret));

        Assert.Contains("AhaSend webhook secret", error.Message);
    }
}
