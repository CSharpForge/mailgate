using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Queue;

/// <summary>QUE-031: which messages can go back into the queue, and how they look afterwards.</summary>
public class QueuedMessageRequeueTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = T0.AddHours(3);

    private static QueuedMessage Failed()
    {
        var message = QueuedMessage.Create("shop", new OutgoingEmail("a@example.test", "Shop", null, "Your order", "<p>Hi</p>", "Hi", "hello@shop.example"), T0, idempotencyKey: "order-1");
        message.MarkFailed(5, "Brevo: timeout", T0.AddMinutes(30));
        return message;
    }

    [Fact]
    public void A_failed_message_goes_back_into_the_queue_due_at_once_with_nothing_left_of_its_failure()
    {
        var message = Failed();
        var id = message.Id;

        Assert.True(message.CanRequeue);
        Assert.True(message.Requeue(Later));

        Assert.Equal(MessageStatus.Queued, message.Status);
        Assert.Equal(0, message.Attempts);
        Assert.Equal(Later, message.NextAttemptAt);
        Assert.Null(message.FinishedAt);
        Assert.Null(message.Provider);
        Assert.Equal(QueuedMessage.RequeuedNote, message.LastError);
        Assert.Equal((id, "shop", "order-1", "Your order"), (message.Id, message.SiteId, message.IdempotencyKey, message.Email.Subject));
    }

    [Fact]
    public void A_failed_message_whose_content_was_erased_cannot_go_back()
    {
        var message = Failed();
        message.EraseContent();

        Assert.True(message.ContentErased);
        Assert.False(message.CanRequeue);
        Assert.False(message.Requeue(Later));
        Assert.Equal(MessageStatus.Failed, message.Status);
    }

    [Fact]
    public void A_failed_test_cannot_go_back()
    {
        var email = new OutgoingEmail("a@example.test", "Shop", null, "mailgate test through Brevo", null, "Hi", "hello@shop.example");
        var test = QueuedMessage.CreateTest("shop", email, "brevo", Core.Queue.SendResult.PermanentFailure("no"), T0);

        Assert.False(test.CanRequeue);
        Assert.False(test.Requeue(Later));
        Assert.Equal(MessageStatus.Failed, test.Status);
    }

    [Fact]
    public void Only_a_failed_message_can_go_back()
    {
        var queued = QueuedMessage.Create("shop", new OutgoingEmail("a@example.test", "Shop", null, "S", null, "Hi"), T0);
        var sent = QueuedMessage.Create("shop", new OutgoingEmail("a@example.test", "Shop", null, "S", null, "Hi"), T0);
        sent.MarkSent("brevo", T0);
        var suppressed = QueuedMessage.Create("shop", new OutgoingEmail("a@example.test", "Shop", null, "S", null, "Hi"), T0);
        suppressed.MarkSuppressed("Recipient is suppressed (HardBounce).", T0);

        Assert.All([queued, sent, suppressed], m => Assert.False(m.Requeue(Later)));
        Assert.Equal(MessageStatus.Sent, sent.Status);
        Assert.Equal(MessageStatus.Suppressed, suppressed.Status);
    }
}
