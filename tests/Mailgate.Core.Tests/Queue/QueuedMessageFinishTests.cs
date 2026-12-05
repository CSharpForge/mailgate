using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Queue;

/// <summary>QUE-030: a message records when it reached a final state, which is what retention counts from.</summary>
public class QueuedMessageFinishTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static QueuedMessage New() =>
        QueuedMessage.Create("site-a", new OutgoingEmail("a@example.test", "Name", null, "Subject", "<p>x</p>", "x"), T0);

    [Fact]
    public void A_new_message_has_not_finished()
    {
        Assert.Null(New().FinishedAt);
    }

    [Fact]
    public void Sending_and_rescheduling_do_not_finish_a_message()
    {
        var message = New();

        message.MarkSending();
        message.Reschedule(T0.AddMinutes(5), 1, "temporary");

        Assert.Null(message.FinishedAt);
    }

    [Fact]
    public void Sent_failed_and_suppressed_each_record_the_time()
    {
        var sent = New();
        sent.MarkSent("brevo", T0.AddMinutes(1));
        var failed = New();
        failed.MarkFailed(3, "x", T0.AddMinutes(2));
        var suppressed = New();
        suppressed.MarkSuppressed("listed", T0.AddMinutes(3));

        Assert.Equal(T0.AddMinutes(1), sent.FinishedAt);
        Assert.Equal(T0.AddMinutes(2), failed.FinishedAt);
        Assert.Equal(T0.AddMinutes(3), suppressed.FinishedAt);
    }

    [Fact]
    public void A_delivery_report_does_not_move_the_time()
    {
        var message = New();
        message.MarkSent("brevo", T0.AddMinutes(1));

        message.ApplyDelivery(Mailgate.Core.Delivery.DeliveryState.Delivered, null, T0.AddDays(2));

        Assert.Equal(T0.AddMinutes(1), message.FinishedAt);
    }
}
