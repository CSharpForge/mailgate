using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Sweego;

namespace Mailgate.Infrastructure.Tests.Webhooks;

/// <summary>HOK-090 to HOK-093 (docs/specs/webhooks.md).</summary>
public class SweegoWebhookReceiverTests
{
    // A vector computed with Python's hmac module from Sweego's documented scheme (base64-decoded secret, HMAC-SHA256 over
    // "{webhook-id}.{webhook-timestamp}.{body}", base64 result), independent of the code under test.
    private const string VectorSecret = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyAhIiMkJSYnKCkqKywtLi8w";
    private const string VectorId = "237e3736c687425d9ea8665216bcfe8a";
    private const string VectorTimestamp = "1731705121";
    private const string VectorBody = """{"event_type":"delivered","timestamp":"2024-11-15T21:12:01+00:00","swg_uid":"02-f55c5646-6e83-4393-a77d-511ef4c98585","recipient":"user@example.test","details":"250 OK"}""";
    private const string VectorSignature = "FGhtL/KUic+hIMGXTmfb1euaOSCqDaTk8CO3LcjJAWE=";

    private const string Secret = "c2VjcmV0LWZvci10ZXN0cy1vbmx5LW5vdC1yZWFsLXNlY3JldC1mb3ItdGVzdHM=";
    private static readonly SweegoWebhookReceiver Receiver = new(Secret);

    private static string Sign(string id, string timestamp, string body, string secret = Secret) =>
        Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret), Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));

    private static WebhookRequest Signed(string body, string id = "evt_1", DateTimeOffset? timestamp = null, string? signature = null)
    {
        var ts = (timestamp ?? Hook.Now).ToUnixTimeSeconds().ToString();
        return Hook.Request(
            body,
            new Dictionary<string, string> { ["webhook-id"] = id, ["webhook-timestamp"] = ts, ["webhook-signature"] = signature ?? Sign(id, ts, body) },
            Hook.Now);
    }

    private static string Event(string type = "delivered", string details = "250 OK") =>
        $$"""{"event_type":"{{type}}","timestamp":"2026-12-08T15:52:32Z","swg_uid":"02-f55c5646-6e83-4393-a77d-511ef4c98585","event_id":"89cd95de-9c9e-41e2-8abe-72bcaf3271ff","idempotency_key":"142f57aa-52f0-5637-9778-30af35d82e03","details":"{{details}}","channel":"email","transaction_id":"3fa85f64-5717-4562-b3fc-2c963f66afa6","recipient":"user@example.test","domain_from":"mail.example.test"}""";

    [Fact]
    public void The_provider_name_is_sweego()
    {
        Assert.Equal("sweego", Receiver.Provider);
    }

    [Fact]
    public void The_independently_computed_vector_is_accepted()
    {
        var receiver = new SweegoWebhookReceiver(VectorSecret);
        var request = Hook.Request(
            VectorBody,
            new Dictionary<string, string> { ["webhook-id"] = VectorId, ["webhook-timestamp"] = VectorTimestamp, ["webhook-signature"] = VectorSignature },
            DateTimeOffset.FromUnixTimeSeconds(1731705121));

        Assert.Equal(DeliveryEventKind.Delivered, Hook.Single(receiver.Receive(request)).Kind);
    }

    [Fact]
    public void A_tampered_body_a_wrong_id_a_wrong_secret_or_a_missing_header_is_unauthorized()
    {
        var body = Event();
        var request = Signed(body);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body + " ", request.Headers, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body, new Dictionary<string, string>(request.Headers) { ["webhook-id"] = "evt_other" }, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, signature: Sign("evt_1", Hook.Now.ToUnixTimeSeconds().ToString(), body, VectorSecret))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body)));
        foreach (var missing in new[] { "webhook-id", "webhook-timestamp", "webhook-signature" })
        {
            var headers = new Dictionary<string, string>(request.Headers);
            headers.Remove(missing);
            Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body, headers, Hook.Now)));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("v1,AAAA")]
    public void A_malformed_signature_header_is_unauthorized(string header)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(Event(), signature: header)));
    }

    [Theory]
    [InlineData(-21599, true)]
    [InlineData(299, true)]
    [InlineData(-21601, false)]
    [InlineData(301, false)]
    public void The_timestamp_must_be_at_most_six_hours_old_and_five_minutes_ahead(int secondsFromNow, bool accepted)
    {
        var outcome = Receiver.Receive(Signed(Event(), timestamp: Hook.Now.AddSeconds(secondsFromNow)));

        Assert.Equal(accepted, outcome is WebhookOutcome.Events);
        Assert.Equal(!accepted, outcome is WebhookOutcome.Unauthorized);
    }

    [Fact]
    public void A_timestamp_that_is_not_a_number_is_unauthorized()
    {
        var headers = new Dictionary<string, string> { ["webhook-id"] = "evt_1", ["webhook-timestamp"] = "yesterday", ["webhook-signature"] = Sign("evt_1", "yesterday", Event()) };

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Event(), headers)));
    }

    [Theory]
    [InlineData("delivered", DeliveryEventKind.Delivered)]
    [InlineData("soft_bounce", DeliveryEventKind.SoftBounce)]
    [InlineData("hard_bounce", DeliveryEventKind.HardBounce)]
    [InlineData("complaint", DeliveryEventKind.Complaint)]
    [InlineData("list_unsub", DeliveryEventKind.Unsubscribed)]
    public void Events_are_mapped_to_mailgate_kinds(string type, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed(Event(type))));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("sweego", item.Provider);
    }

    [Theory]
    [InlineData("email_sent")]
    [InlineData("email_opened")]
    [InlineData("email_clicked")]
    [InlineData("email_clicked_unsub")]
    [InlineData("email_inbound")]
    [InlineData("sms_delivered")]
    public void Other_types_are_ignored_but_still_accepted(string type)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed(Event(type)))));
    }

    [Fact]
    public void Recipient_uid_detail_and_time_are_read_from_the_fields()
    {
        var item = Hook.Single(Receiver.Receive(Signed(Event("hard_bounce", "550 no such user"))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("02-f55c5646-6e83-4393-a77d-511ef4c98585", item.ProviderMessageId);
        Assert.Equal("550 no such user", item.Detail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T15:52:32Z"), item.OccurredAt);
    }

    [Fact]
    public void A_list_of_events_is_read_too()
    {
        var body = $"[{Event("delivered")},{Event("hard_bounce")}]";

        Assert.Equal([DeliveryEventKind.Delivered, DeliveryEventKind.HardBounce], Hook.EventsOf(Receiver.Receive(Signed(body))).Select(e => e.Kind));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    public void A_signed_body_that_is_not_an_event_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Signed(body)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("not base64!!")]
    public void Refuses_to_be_built_without_a_valid_webhook_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new SweegoWebhookReceiver(secret));

        Assert.Contains("Sweego webhook secret", error.Message);
    }
}
