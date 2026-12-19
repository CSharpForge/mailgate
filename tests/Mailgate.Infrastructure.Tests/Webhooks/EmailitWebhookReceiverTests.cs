using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Emailit;

namespace Mailgate.Infrastructure.Tests.Webhooks;

/// <summary>HOK-130 to HOK-133 (docs/specs/webhooks.md).</summary>
public class EmailitWebhookReceiverTests
{
    // Emailit's own test vector (https://emailit.com/docs/webhooks/request-signature/), also checked with Python's hmac module.
    private const string VectorSecret = "whsec_4f2a9c1e7b3d5a8f0e6c2b9d4a7f1e3c5b8d0a2f6e9c3b7d1a5f8e2c4b6d9a0f";
    private const string VectorTimestamp = "1790846045";
    private const string VectorBody = """[{"event_id":"evt_2xGk7Nq1VbD5sR8tLmW3eYhC6aP","type":"email.delivered"}]""";
    private const string VectorSignature = "7242b580f77ec488f8ac21b57f092e3db61a431694f13074c7b4c85a4dd04be3";

    private const string Secret = "whsec_0000000000000000000000000000000000000000000000000000000000000001";
    private static readonly EmailitWebhookReceiver Receiver = new(Secret);

    private static string Sign(string timestamp, string body, string secret = Secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}")));

    private static WebhookRequest Signed(string body, DateTimeOffset? timestamp = null, string? signature = null)
    {
        var ts = (timestamp ?? Hook.Now).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Hook.Request(
            body,
            new Dictionary<string, string> { ["X-Emailit-Timestamp"] = ts, ["X-Emailit-Signature"] = signature ?? Sign(ts, body) },
            Hook.Now);
    }

    private static string Email(string type = "email.delivered", string status = "delivered", string extra = "")
    {
        var email = """{"id":"em_4KYof1ZzXndZE2VPi0DgULiekG8","object":"email","from":"no-reply@mail.example.test","to":"user@example.test","subject":"Hi","status":"STATUS","meta":null,"updated_at":"2026-12-19T15:52:32.123456+00:00","created_at":"2026-12-19T15:50:00+00:00"EXTRA}"""
            .Replace("STATUS", status, StringComparison.Ordinal)
            .Replace("EXTRA", extra, StringComparison.Ordinal);
        return $$$"""{"event_id":"evt_2xGk7Nq1VbD5sR8tLmW3eYhC6aP","type":"{{{type}}}","object":{{{email}}},"data":{"object":{{{email}}}}}""";
    }

    private static string Batch(params string[] events) => "[" + string.Join(",", events) + "]";

    [Fact]
    public void The_provider_name_is_emailit()
    {
        Assert.Equal("emailit", Receiver.Provider);
    }

    // HOK-130
    [Fact]
    public void Emailits_published_vector_is_accepted()
    {
        var receiver = new EmailitWebhookReceiver(VectorSecret);
        var request = Hook.Request(
            VectorBody,
            new Dictionary<string, string> { ["X-Emailit-Timestamp"] = VectorTimestamp, ["X-Emailit-Signature"] = VectorSignature },
            DateTimeOffset.FromUnixTimeSeconds(1790846045));

        Assert.Empty(Hook.EventsOf(receiver.Receive(request)));
        Assert.IsType<WebhookOutcome.Events>(receiver.Receive(Hook.Request(
            VectorBody,
            new Dictionary<string, string> { ["X-Emailit-Timestamp"] = VectorTimestamp, ["X-Emailit-Signature"] = VectorSignature.ToUpperInvariant() },
            DateTimeOffset.FromUnixTimeSeconds(1790846045))));
    }

    // HOK-130
    [Fact]
    public void A_tampered_body_a_changed_timestamp_a_wrong_secret_or_a_missing_header_is_unauthorized()
    {
        var body = Batch(Email());
        var request = Signed(body);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body + " ", request.Headers, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(
            body, new Dictionary<string, string>(request.Headers) { ["X-Emailit-Timestamp"] = (Hook.Now.ToUnixTimeSeconds() + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) }, Hook.Now)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, signature: Sign(Hook.Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), body, VectorSecret))));
        foreach (var missing in new[] { "X-Emailit-Timestamp", "X-Emailit-Signature" })
        {
            var headers = new Dictionary<string, string>(request.Headers);
            headers.Remove(missing);
            Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body, headers, Hook.Now)));
        }
    }

    // HOK-130
    [Theory]
    [InlineData("")]
    [InlineData("not hex")]
    [InlineData("7242b580")]
    [InlineData("v1,7242b580f77ec488f8ac21b57f092e3db61a431694f13074c7b4c85a4dd04be3")]
    public void A_malformed_signature_is_unauthorized(string header)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(Batch(Email()), signature: header)));
    }

    // HOK-131
    [Theory]
    [InlineData(-299, true)]
    [InlineData(299, true)]
    [InlineData(-301, false)]
    [InlineData(301, false)]
    public void The_timestamp_must_be_within_five_minutes_either_way(int secondsFromNow, bool accepted)
    {
        var outcome = Receiver.Receive(Signed(Batch(Email()), timestamp: Hook.Now.AddSeconds(secondsFromNow)));

        Assert.Equal(accepted, outcome is WebhookOutcome.Events);
    }

    // HOK-132
    [Theory]
    [InlineData("email.delivered", DeliveryEventKind.Delivered)]
    [InlineData("email.attempted", DeliveryEventKind.Deferred)]
    [InlineData("email.bounced", DeliveryEventKind.HardBounce)]
    [InlineData("email.complained", DeliveryEventKind.Complaint)]
    [InlineData("email.suppressed", DeliveryEventKind.Blocked)]
    [InlineData("email.rejected", DeliveryEventKind.Blocked)]
    [InlineData("email.held", DeliveryEventKind.Blocked)]
    [InlineData("email.unsubscribed", DeliveryEventKind.Unsubscribed)]
    public void Events_are_mapped_to_mailgate_kinds(string type, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed(Batch(Email(type)))));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("emailit", item.Provider);
    }

    // HOK-132: email.failed is about a bounce message Emailit could not read, not about an email that was sent.
    [Theory]
    [InlineData("email.failed")]
    [InlineData("email.accepted")]
    [InlineData("email.scheduled")]
    [InlineData("email.loaded")]
    [InlineData("email.clicked")]
    [InlineData("domain.updated")]
    [InlineData("suppression.created")]
    public void Other_types_are_ignored_but_still_accepted(string type)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed(Batch(Email(type))))));
    }

    // HOK-133
    [Fact]
    public void Recipient_id_and_time_are_read_from_the_email_object()
    {
        var item = Hook.Single(Receiver.Receive(Signed(Batch(Email("email.bounced", "bounced")))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("em_4KYof1ZzXndZE2VPi0DgULiekG8", item.ProviderMessageId);
        Assert.Null(item.Detail);
        Assert.Equal(DateTimeOffset.Parse("2026-12-19T15:52:32.123456+00:00", System.Globalization.CultureInfo.InvariantCulture), item.OccurredAt);
    }

    // HOK-133
    [Fact]
    public void A_temporary_failure_carries_the_smtp_response_as_its_detail()
    {
        var extra = ""","smtp_code":451,"smtp_enhanced_code":"4.7.1","smtp_response":"451 4.7.1 try again later" """;

        Assert.Equal("451 4.7.1 try again later", Hook.Single(Receiver.Receive(Signed(Batch(Email("email.attempted", "attempted", extra))))).Detail);
    }

    // HOK-133
    [Fact]
    public void A_batch_of_events_and_a_single_event_are_both_read()
    {
        var batch = Hook.EventsOf(Receiver.Receive(Signed(Batch(Email("email.delivered"), Email("email.complained"), Email("email.loaded")))));
        Assert.Equal([DeliveryEventKind.Delivered, DeliveryEventKind.Complaint], batch.Select(e => e.Kind));

        Assert.Equal(DeliveryEventKind.Delivered, Hook.Single(Receiver.Receive(Signed(Email()))).Kind);
    }

    // HOK-133
    [Fact]
    public void The_top_level_object_is_used_when_data_has_none()
    {
        var body = """[{"event_id":"evt_1","type":"email.bounced","object":{"id":"em_top","object":"email","to":"user@example.test","created_at":"2026-12-19T15:50:00+00:00"}}]""";

        var item = Hook.Single(Receiver.Receive(Signed(body)));

        Assert.Equal(("em_top", "user@example.test"), (item.ProviderMessageId, item.Email));
        Assert.Equal(DateTimeOffset.Parse("2026-12-19T15:50:00+00:00", System.Globalization.CultureInfo.InvariantCulture), item.OccurredAt);
    }

    // HOK-133
    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    public void A_signed_body_that_is_not_an_event_or_a_list_of_events_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Signed(body)));
    }

    // HOK-130
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("aha-whsec-abc")]
    [InlineData("whsec_")]
    public void Refuses_to_be_built_without_a_valid_webhook_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new EmailitWebhookReceiver(secret));

        Assert.Contains("Emailit webhook secret", error.Message);
    }
}
