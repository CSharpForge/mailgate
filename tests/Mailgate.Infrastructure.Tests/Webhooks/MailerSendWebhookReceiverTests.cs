using System.Security.Cryptography;
using System.Text;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.MailerSend;

namespace Mailgate.Infrastructure.Tests.Webhooks;

public class MailerSendWebhookReceiverTests
{
    private const string Secret = "not-a-real-mailersend-signing-secret";
    private static readonly MailerSendWebhookReceiver Receiver = new(Secret);

    private static string Sign(string body, string key = Secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(body)));

    private static WebhookOutcome Receive(string body, string? signature = null) =>
        Receiver.Receive(Hook.Request(body, new Dictionary<string, string> { ["Signature"] = signature ?? Sign(body) }));

    /// <summary>A version 2 event as in MailerSend's documentation.</summary>
    private static string Body(string type, string meta = "[]") =>
        $$$"""{"type":"{{{type}}}","created_at":"2024-11-15T21:11:40.000000Z","data":{"id":"6892766a5b66e2daf3dc9155","domain_id":"yv69oxl5kl785kw2","message_id":"6892766ae78995a317577aa1","email_id":"6892766a8d52ba62543d5e71","type":"sent","subject":"Secret subject","recipient":"user@example.test","tags":[],"meta":{{{meta}}}}}""";

    [Fact]
    public void The_provider_name_is_mailersend()
    {
        Assert.Equal("mailersend", Receiver.Provider);
    }

    [Fact]
    public void A_correct_signature_is_accepted_in_either_letter_case()
    {
        var body = Body("activity.delivered");

        Assert.IsType<WebhookOutcome.Events>(Receive(body));
        Assert.IsType<WebhookOutcome.Events>(Receive(body, Sign(body).ToUpperInvariant()));
    }

    [Fact]
    public void A_missing_wrong_or_foreign_signature_is_unauthorized()
    {
        var body = Body("activity.delivered");

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(body)));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(body, ""));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(body, "not-hex"));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(body, Sign(body, "another-secret")));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receive(body, Sign(body + " ")));
    }

    [Theory]
    [InlineData("activity.delivered", DeliveryEventKind.Delivered)]
    [InlineData("activity.deferred", DeliveryEventKind.Deferred)]
    [InlineData("activity.soft_bounced", DeliveryEventKind.SoftBounce)]
    [InlineData("activity.hard_bounced", DeliveryEventKind.HardBounce)]
    [InlineData("activity.spam_complaint", DeliveryEventKind.Complaint)]
    [InlineData("activity.unsubscribed", DeliveryEventKind.Unsubscribed)]
    [InlineData("activity.suppressed", DeliveryEventKind.Blocked)]
    public void Events_are_mapped_to_mailgate_kinds(string type, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receive(Body(type)));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("mailersend", item.Provider);
    }

    [Theory]
    [InlineData("activity.sent")]
    [InlineData("activity.opened")]
    [InlineData("activity.clicked")]
    [InlineData("webhook.test")]
    [InlineData("maintenance.start")]
    public void Other_events_are_ignored_but_still_accepted(string type)
    {
        Assert.Empty(Hook.EventsOf(Receive(Body(type))));
    }

    [Fact]
    public void Recipient_message_id_reason_and_time_are_read_from_the_documented_fields()
    {
        var item = Hook.Single(Receive(Body("activity.hard_bounced", """{"bounce_code":550,"bounce_type":"hard","bounce_reason":"mailbox does not exist"}""")));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("6892766ae78995a317577aa1", item.ProviderMessageId);
        Assert.Equal("mailbox does not exist", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705100), item.OccurredAt);
    }

    [Fact]
    public void The_older_nested_fields_are_also_read()
    {
        var body = """{"type":"activity.spam_complaint","created_at":"2024-11-15T21:11:40Z","data":{"email":{"message":{"id":"abc123"},"recipient":{"email":"user@example.test"}}}}""";

        var item = Hook.Single(Receive(body));

        Assert.Equal("abc123", item.ProviderMessageId);
        Assert.Equal("user@example.test", item.Email);
    }

    [Fact]
    public void The_recipient_may_be_given_as_data_email_and_missing_fields_are_null()
    {
        var withEmail = Hook.Single(Receive("""{"type":"activity.delivered","data":{"email":"user@example.test"}}"""));
        var bare = Hook.Single(Receive("""{"type":"activity.delivered"}"""));

        Assert.Equal("user@example.test", withEmail.Email);
        Assert.Null(bare.Email);
        Assert.Null(bare.ProviderMessageId);
        Assert.Null(bare.Detail);
        Assert.Null(bare.OccurredAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    public void A_signed_body_that_is_not_an_event_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receive(body));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Refuses_to_be_built_without_a_signing_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new MailerSendWebhookReceiver(secret));

        Assert.Contains("Mailgate:Webhooks:MailerSend:SigningSecret", error.Message);
    }
}
