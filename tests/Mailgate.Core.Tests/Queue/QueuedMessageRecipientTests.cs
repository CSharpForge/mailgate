using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Queue;

// QUE-033, SUP-008, DLV-009: a message's recipients, the ones left out as suppressed, and delivery per recipient.
public class QueuedMessageRecipientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static QueuedMessage Message() => QueuedMessage.Create(
        "site-a",
        new OutgoingEmail(
            "a@example.test",
            "Site",
            null,
            "Hi",
            null,
            "Hi",
            "from@site.test",
            [new Recipient("b@example.test", RecipientKind.To), new Recipient("c@example.test", RecipientKind.Cc), new Recipient("d@example.test", RecipientKind.Bcc)],
            [new EmailAttachment("a.pdf", "application/pdf", [1, 2, 3])]),
        Now);

    [Fact]
    public void A_new_message_lists_every_recipient_in_order()
    {
        var message = Message();

        Assert.Equal(
            ["0:To:a@example.test", "1:To:b@example.test", "2:Cc:c@example.test", "3:Bcc:d@example.test"],
            message.Recipients.Select(r => $"{r.Position}:{r.Kind}:{r.Address}"));
    }

    [Fact]
    public void Suppressed_recipients_are_left_out_of_what_is_sent_and_the_first_to_left_leads()
    {
        var message = Message();
        message.Recipients[0].MarkSuppressed();
        message.Recipients[2].MarkSuppressed();

        var email = message.SendableEmail()!;

        Assert.Equal("b@example.test", email.To);
        Assert.Equal(["To:b@example.test", "Bcc:d@example.test"], email.AllRecipients.Select(r => $"{r.Kind}:{r.Address}"));
        Assert.Single(email.Files);
    }

    [Fact]
    public void Nothing_is_sendable_when_no_to_address_is_left()
    {
        var message = Message();
        message.Recipients[0].MarkSuppressed();
        message.Recipients[1].MarkSuppressed();

        Assert.Null(message.SendableEmail());
    }

    [Fact]
    public void Each_recipient_gets_its_own_provider_id_or_the_messages()
    {
        var message = Message();
        message.Recipients[3].MarkSuppressed();

        message.MarkSent("mailjet", Now, "100", new Dictionary<string, string> { ["b@example.test"] = "<200>" });

        Assert.Equal(["100", "200", "100", null], message.Recipients.Select(r => r.ProviderMessageId));
    }

    [Fact]
    public void A_report_goes_to_the_recipient_it_names_and_raises_the_message()
    {
        var message = Message();
        message.MarkSent("brevo", Now, "m1");

        Assert.True(message.ApplyDelivery(DeliveryState.HardBounced, "gone", Now, "C@Example.test", "m1"));

        Assert.Equal([null, null, DeliveryState.HardBounced, null], message.Recipients.Select(r => r.Delivery));
        Assert.Equal(DeliveryState.HardBounced, message.Delivery);

        // A lower state for another recipient changes that recipient but not the message (DLV-003).
        Assert.True(message.ApplyDelivery(DeliveryState.Delivered, null, Now, "a@example.test", "m1"));
        Assert.Equal(DeliveryState.Delivered, message.Recipients[0].Delivery);
        Assert.Equal(DeliveryState.HardBounced, message.Delivery);
    }

    [Fact]
    public void A_report_naming_no_recipient_goes_to_every_recipient_its_id_covers()
    {
        var message = Message();
        message.MarkSent("ahasend", Now, "x1", new Dictionary<string, string> { ["a@example.test"] = "x1", ["b@example.test"] = "x2" });

        message.ApplyDelivery(DeliveryState.Delivered, null, Now, null, "x2");
        Assert.Equal([null, DeliveryState.Delivered, null, null], message.Recipients.Select(r => r.Delivery));

        var other = Message();
        other.MarkSent("brevo", Now, "m1");
        other.ApplyDelivery(DeliveryState.Delivered, null, Now, "stranger@example.test", "m1");
        Assert.All(other.Recipients, r => Assert.Equal(DeliveryState.Delivered, r.Delivery));
    }

    [Fact]
    public void Erasing_the_content_drops_the_files_and_keeps_the_recipients()
    {
        var message = Message();
        message.MarkSent("brevo", Now);

        Assert.True(message.EraseContent());

        Assert.Empty(message.Email.Files);
        Assert.Equal(4, message.Recipients.Count);
    }
}
