using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Maileroo;

namespace Mailgate.Infrastructure.Tests.Webhooks;

/// <summary>HOK-110 to HOK-112 (docs/specs/webhooks.md).</summary>
public class MailerooWebhookReceiverTests
{
    // Computed with Python's hmac module from Maileroo's documented scheme: hex HMAC-SHA256 of the raw body, keyed with the secret.
    private const string VectorSecret = "maileroo-vector-secret-for-tests";
    private const string VectorBody = """{"domain_id":123,"event_data":{"reason":"452-4.2.2 mailbox full","to":"user@example.test"},"event_id":"0dc2204928b817f0","event_time":1710545557,"event_type":"failed","inserted_at":"2024-03-15T23:32:37.427Z","message_id":"<x@mail.example.test>","message_reference_id":"982e548d6b5ff15562272aa42b1f4517","tags":null,"user_id":123}""";
    private const string VectorSignature = "02a797113dbbe9a849167c1f9f6ed9606232ec4ec08fdf350eaf4f309ed413c4";

    private const string Secret = "not-a-real-maileroo-webhook-secret";
    private static readonly MailerooWebhookReceiver Receiver = new(Secret);

    private static string Sign(string body, string secret = Secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    private static WebhookRequest Signed(string body, string? signature = null) =>
        Hook.Request(body, new Dictionary<string, string> { ["x-maileroo-signature"] = signature ?? Sign(body) });

    private static string Event(string type = "delivered", string data = """{"to":"user@example.test"}""") =>
        $$"""{"domain_id":1,"event_data":{{data}},"event_id":"e1","event_time":1731705100,"event_type":"{{type}}","inserted_at":"2024-11-15T21:11:40.000Z","message_id":"<x@mail.example.test>","message_reference_id":"982e548d6b5ff15562272aa42b1f4517","tags":null,"user_id":1}""";

    [Fact]
    public void The_provider_name_is_maileroo()
    {
        Assert.Equal("maileroo", Receiver.Provider);
    }

    [Fact]
    public void The_independently_computed_vector_is_accepted_in_any_letter_case()
    {
        var receiver = new MailerooWebhookReceiver(VectorSecret);

        Assert.Equal(DeliveryEventKind.HardBounce, Hook.Single(receiver.Receive(Signed(VectorBody, VectorSignature))).Kind);
        Assert.Equal(DeliveryEventKind.HardBounce, Hook.Single(receiver.Receive(Signed(VectorBody, VectorSignature.ToUpperInvariant()))).Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not hex")]
    [InlineData("02a797113dbbe9a849167c1f9f6ed9606232ec4ec08fdf350eaf4f309ed413c5")]
    public void A_missing_wrong_or_malformed_signature_is_unauthorized(string? signature)
    {
        var request = signature is null ? Hook.Request(Event()) : Signed(Event(), signature);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(request));
    }

    [Fact]
    public void A_tampered_body_or_another_secret_is_unauthorized()
    {
        var body = Event();

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body + " ", Sign(body))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Signed(body, Sign(body, VectorSecret))));
    }

    [Theory]
    [InlineData("delivered", DeliveryEventKind.Delivered)]
    [InlineData("deferred", DeliveryEventKind.Deferred)]
    [InlineData("failed", DeliveryEventKind.HardBounce)]
    [InlineData("rejected", DeliveryEventKind.Blocked)]
    [InlineData("complained", DeliveryEventKind.Complaint)]
    public void Events_are_mapped_to_mailgate_kinds(string type, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Signed(Event(type))));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("maileroo", item.Provider);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("opened")]
    [InlineData("clicked")]
    [InlineData("something_new")]
    public void Other_types_are_ignored_but_still_accepted(string type)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Signed(Event(type)))));
    }

    [Fact]
    public void Recipient_reference_id_reason_and_time_are_read_from_the_fields()
    {
        var item = Hook.Single(Receiver.Receive(Signed(Event("failed", """{"reason":"550 no such user","to":"user@example.test"}"""))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("982e548d6b5ff15562272aa42b1f4517", item.ProviderMessageId);
        Assert.Equal("550 no such user", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705100), item.OccurredAt);
    }

    [Fact]
    public void A_rejected_event_reads_the_first_recipient_and_the_reject_reason()
    {
        var item = Hook.Single(Receiver.Receive(Signed(Event("rejected", """{"from":["no-reply@mail.example.test"],"to":["user@example.test"],"reject_reason":"On the suppression list."}"""))));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("On the suppression list.", item.Detail);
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
    public void Refuses_to_be_built_without_a_webhook_secret(string secret)
    {
        Assert.Contains("Maileroo webhook secret", Assert.Throws<ArgumentException>(() => new MailerooWebhookReceiver(secret)).Message);
    }
}
