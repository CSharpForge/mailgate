using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Resend;

namespace Mailgate.Infrastructure.Tests.Webhooks;

public class ResendWebhookReceiverTests
{
    // Svix's published example (https://docs.svix.com/receiving/verifying-payloads/how-manual), recomputed independently.
    private const string DocSecret = "whsec_plJ3nmyCDGBKInavdOK15jsl";
    private const string DocId = "msg_loFOjxBNrRLzqYUf";
    private const string DocTimestamp = "1731705121";
    private const string DocBody = """{"event_type":"ping","data":{"success":true}}""";
    private const string DocSignature = "v1,rAvfW3dJ/X/qxhsaXPOyyCGmRKsaKWcsNccKXlIktD0=";

    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private static readonly ResendWebhookReceiver Receiver = new(Secret);

    private static string Sign(string id, string timestamp, string body, string secret = Secret)
    {
        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var signed = Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}");
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed));
    }

    private static WebhookRequest Signed(string body, string id = "msg_1", DateTimeOffset? timestamp = null, string? signature = null, DateTimeOffset? now = null)
    {
        var ts = (timestamp ?? Hook.Now).ToUnixTimeSeconds().ToString();
        return Hook.Request(
            body,
            new Dictionary<string, string> { ["svix-id"] = id, ["svix-timestamp"] = ts, ["svix-signature"] = signature ?? Sign(id, ts, body) },
            now ?? Hook.Now);
    }

    private static string Delivered(string type = "email.delivered", string extraData = "") =>
        $$$"""{"type":"{{{type}}}","created_at":"2026-12-04T10:00:00.000Z","data":{"email_id":"56761188-7520-42d8-8898-ff6fc54ce618","message_id":"<111@email.example.com>","from":"Acme <a@example.test>","to":["user@example.test"],"subject":"Hi"{{{extraData}}}}}""";

    [Fact]
    public void The_provider_name_is_resend()
    {
        Assert.Equal("resend", Receiver.Provider);
    }

    [Fact]
    public void Svixs_published_test_vector_is_accepted()
    {
        var receiver = new ResendWebhookReceiver(DocSecret);
        var request = Hook.Request(
            DocBody,
            new Dictionary<string, string> { ["svix-id"] = DocId, ["svix-timestamp"] = DocTimestamp, ["svix-signature"] = DocSignature },
            DateTimeOffset.FromUnixTimeSeconds(1731705121));

        // The body is not an email event, so it is accepted and ignored: the signature is what is being checked.
        Assert.Empty(Hook.EventsOf(receiver.Receive(request)));
    }

    [Fact]
    public void Svixs_second_published_vector_agrees_with_the_signing_code()
    {
        var signature = Sign("msg_p5jXN8AQM9LWM0D4loKWxJek", "1614265330", """{"test": 2432232314}""", "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw");

        Assert.Equal("v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=", signature);
    }

    [Fact]
    public void One_valid_signature_among_several_is_enough_and_other_versions_are_skipped()
    {
        var body = Delivered();
        var good = Sign("msg_1", Hook.Now.ToUnixTimeSeconds().ToString(), body);
        var header = $"v1,AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA= v2,whatever {good}";

        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Signed(body, signature: header)));
    }

    [Fact]
    public void A_tampered_body_a_wrong_id_a_wrong_secret_or_a_missing_header_is_unauthorized()
    {
        var body = Delivered();
        var request = Signed(body);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body + " ", request.Headers, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body, new Dictionary<string, string>(request.Headers) { ["svix-id"] = "msg_other" }, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, signature: Sign("msg_1", Hook.Now.ToUnixTimeSeconds().ToString(), body, DocSecret))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body)));
        foreach (var missing in new[] { "svix-id", "svix-timestamp", "svix-signature" })
        {
            var headers = new Dictionary<string, string>(request.Headers);
            headers.Remove(missing);
            Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body, headers, Hook.Now)));
        }
    }

    [Theory]
    [InlineData("v1,")]
    [InlineData("v1,not base64!")]
    [InlineData("garbage")]
    [InlineData("")]
    public void A_malformed_signature_header_is_unauthorized(string header)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(Delivered(), signature: header)));
    }

    [Theory]
    [InlineData(-299, true)]
    [InlineData(299, true)]
    [InlineData(-301, false)]
    [InlineData(301, false)]
    [InlineData(-86400, false)]
    public void The_timestamp_must_be_within_five_minutes_either_way(int secondsFromNow, bool accepted)
    {
        var body = Delivered();
        var request = Signed(body, timestamp: Hook.Now.AddSeconds(secondsFromNow));

        var outcome = Receiver.Receive(request);

        Assert.Equal(accepted, outcome is WebhookOutcome.Events);
        Assert.Equal(!accepted, outcome is WebhookOutcome.Unauthorized);
    }

    [Fact]
    public void A_timestamp_that_is_not_a_number_is_unauthorized()
    {
        var headers = new Dictionary<string, string> { ["svix-id"] = "msg_1", ["svix-timestamp"] = "yesterday", ["svix-signature"] = Sign("msg_1", "yesterday", Delivered()) };

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Delivered(), headers)));
    }

    [Theory]
    [InlineData("email.delivered", "", DeliveryEventKind.Delivered)]
    [InlineData("email.delivery_delayed", "", DeliveryEventKind.Deferred)]
    [InlineData("email.complained", "", DeliveryEventKind.Complaint)]
    [InlineData("email.suppressed", ",\"suppressed\":{\"message\":\"on suppression list\",\"type\":\"OnAccountSuppressionList\"}", DeliveryEventKind.Blocked)]
    [InlineData("email.bounced", ",\"bounce\":{\"type\":\"Permanent\",\"subType\":\"Suppressed\",\"message\":\"no such user\"}", DeliveryEventKind.HardBounce)]
    [InlineData("email.bounced", ",\"bounce\":{\"type\":\"Temporary\",\"subType\":\"MailboxFull\",\"message\":\"mailbox full\"}", DeliveryEventKind.SoftBounce)]
    [InlineData("email.bounced", ",\"bounce\":{\"type\":\"Undetermined\",\"message\":\"unknown\"}", DeliveryEventKind.SoftBounce)]
    [InlineData("email.bounced", "", DeliveryEventKind.SoftBounce)]
    public void Events_are_mapped_to_mailgate_kinds(string type, string extra, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed(Delivered(type, extra))));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("resend", item.Provider);
    }

    [Theory]
    [InlineData("email.sent")]
    [InlineData("email.opened")]
    [InlineData("email.clicked")]
    [InlineData("email.failed")]
    [InlineData("email.scheduled")]
    [InlineData("domain.created")]
    [InlineData("contact.updated")]
    public void Other_types_are_ignored_but_still_accepted(string type)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed(Delivered(type)))));
    }

    [Fact]
    public void Recipient_email_id_detail_and_time_are_read_from_the_fields()
    {
        var item = Hook.Single(Receiver.Receive(Signed(Delivered("email.bounced", ",\"bounce\":{\"type\":\"Permanent\",\"message\":\"no such user\"}"))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("56761188-7520-42d8-8898-ff6fc54ce618", item.ProviderMessageId);
        Assert.Equal("no such user", item.Detail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T10:00:00.000Z"), item.OccurredAt);
    }

    [Fact]
    public void A_recipient_given_as_a_plain_string_is_read_too()
    {
        var body = """{"type":"email.delivered","data":{"email_id":"e1","to":"solo@example.test"}}""";

        Assert.Equal("solo@example.test", Hook.Single(Receiver.Receive(Signed(body))).Email);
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
    [InlineData("plainsecret")]
    [InlineData("whsec_")]
    [InlineData("whsec_not base64!!")]
    public void Refuses_to_be_built_without_a_valid_signing_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new ResendWebhookReceiver(secret));

        Assert.Contains("Mailgate:Webhooks:Resend:SigningSecret", error.Message);
    }
}
