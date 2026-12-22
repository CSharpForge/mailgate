using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.SendPulse;

namespace Mailgate.Infrastructure.Tests.Webhooks;

/// <summary>HOK-140 to HOK-142 (docs/specs/webhooks.md). The body has the shape of a real report captured on 2026-12-21.</summary>
public class SendPulseWebhookReceiverTests
{
    private const string Secret = "not-a-real-sendpulse-secret";

    // Computed with Python's hmac module: hmac.new(Secret, VectorBody, sha256).hexdigest().
    private const string VectorBody = """{"user_id":1,"scope":"smtp","event_type":"delivered","occurred_at":"2026-12-22T01:05:12+00:00","data":{}}""";
    private const string VectorSignature = "f1ab6ae9c40c8c311f58dd823423152fff0eaaee36afb2727bc7ee494f2718b8";

    private static readonly SendPulseWebhookReceiver Receiver = new(Secret);

    private static string Sign(string body, string secret = Secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    private static WebhookRequest Signed(string body, string? signature = null) =>
        Hook.Request(body, new Dictionary<string, string> { ["X-Signature"] = signature ?? Sign(body) });

    private static string Report(string type = "delivered", string scope = "smtp") => $$"""
        {
          "0": {
            "smtp_server_response_code": 250, "smtp_server_response_subcode": null, "sender": "no-reply@mail.example.test",
            "smtp_server_response": "legacy response", "timestamp": 1797901512, "message_id": "legacy-id",
            "recipient": "legacy@example.test", "event": "{{type}}", "subject": "Hi"
          },
          "user_id": 1, "scope": "{{scope}}", "event_type": "{{type}}", "occurred_at": "2026-12-22T01:05:12+00:00",
          "data": {
            "email_id": "abc123-1def45-gh", "action": "{{type}}", "user_id": 1,
            "data": {
              "smtp_server_response_code": 250, "smtp_server_response_subcode": null, "sender": "no-reply@mail.example.test",
              "smtp_server_response": "=> user@example.test MX: mx.example.test RESP: completed", "recipient": "user@example.test", "subject": "Hi"
            }
          }
        }
        """;

    [Fact]
    public void The_provider_name_is_sendpulse() => Assert.Equal("sendpulse", Receiver.Provider);

    // HOK-140
    [Fact]
    public void A_signature_made_by_another_implementation_is_accepted_in_any_letter_case()
    {
        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Signed(VectorBody, "sha256=" + VectorSignature)));
        Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Signed(VectorBody, "sha256=" + VectorSignature.ToUpperInvariant())));
    }

    // HOK-140
    [Fact]
    public void A_tampered_body_a_wrong_secret_or_a_missing_signature_is_unauthorized()
    {
        var body = Report();

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body + " ", Sign(body))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, Sign(body, "another-secret"))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body)));
    }

    // HOK-140
    [Theory]
    [InlineData("")]
    [InlineData("sha256=")]
    [InlineData("sha256=not hex")]
    [InlineData("sha256=7242b580")]
    [InlineData("sha1=" + VectorSignature)]
    [InlineData(VectorSignature)]
    public void A_malformed_signature_is_unauthorized(string header) =>
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(VectorBody, header)));

    // HOK-140
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Refuses_to_be_built_without_a_secret(string secret) =>
        Assert.Contains("SendPulse webhook secret", Assert.Throws<ArgumentException>(() => new SendPulseWebhookReceiver(secret)).Message);

    // HOK-141
    [Theory]
    [InlineData("delivered", DeliveryEventKind.Delivered)]
    [InlineData("soft_bounces", DeliveryEventKind.SoftBounce)]
    [InlineData("undelivered", DeliveryEventKind.SoftBounce)]
    [InlineData("hard_bounces", DeliveryEventKind.HardBounce)]
    [InlineData("spam", DeliveryEventKind.Complaint)]
    [InlineData("spam_by_user", DeliveryEventKind.Complaint)]
    [InlineData("unsubscribed", DeliveryEventKind.Unsubscribed)]
    public void Events_are_mapped_to_mailgate_kinds(string type, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed(Report(type))));

        Assert.Equal(("sendpulse", expected), (item.Provider, item.Kind));
    }

    // HOK-141
    [Theory]
    [InlineData("opened", "smtp")]
    [InlineData("clicked", "smtp")]
    [InlineData("resubscribed", "smtp")]
    [InlineData("delivered", "email_service")]
    [InlineData("unsubscribed", "sms")]
    public void Other_events_and_other_sendpulse_services_are_ignored_but_accepted(string type, string scope) =>
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed(Report(type, scope)))));

    // HOK-141: SendPulse's "Test request" button sends no scope and empty data.
    [Fact]
    public void Sendpulses_test_request_is_accepted_without_an_event() =>
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed("""{"user_id":1,"event_type":"test","occurred_at":"2026-12-22T01:05:12+00:00","data":[]}"""))));

    // HOK-142
    [Fact]
    public void Recipient_id_detail_and_time_are_read_from_the_report()
    {
        var item = Hook.Single(Receiver.Receive(Signed(Report("hard_bounces"))));

        Assert.Equal("abc123-1def45-gh", item.ProviderMessageId);
        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("=> user@example.test MX: mx.example.test RESP: completed", item.Detail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-22T01:05:12+00:00", CultureInfo.InvariantCulture), item.OccurredAt);
    }

    // HOK-142
    [Theory]
    [InlineData("""{"scope":"smtp","event_type":"hard_bounces"}""")]
    [InlineData("""{"scope":"smtp","event_type":"hard_bounces","occurred_at":"soon","data":[]}""")]
    [InlineData("""{"scope":"smtp","event_type":"hard_bounces","data":{"email_id":null,"data":"none"}}""")]
    public void A_report_with_missing_or_odd_fields_is_still_read(string body)
    {
        var item = Hook.Single(Receiver.Receive(Signed(body)));

        Assert.Equal(DeliveryEventKind.HardBounce, item.Kind);
        Assert.Null(item.ProviderMessageId);
        Assert.Null(item.Email);
        Assert.Null(item.Detail);
        Assert.Null(item.OccurredAt);
    }

    // HOK-142
    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    public void A_signed_body_that_is_not_an_event_is_malformed(string body) =>
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Signed(body)));
}
