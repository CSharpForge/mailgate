using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Delivery;

public class DeliveryTrackingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private static QueuedMessage Sent()
    {
        var message = QueuedMessage.Create("site-a", new OutgoingEmail("user@example.test", "Site A", null, "Hi", null, "Hi"), Now);
        message.MarkSent("brevo", Now, "abc");
        return message;
    }

    [Fact]
    public void A_sent_message_has_no_delivery_state_yet_and_keeps_the_provider_id()
    {
        var message = Sent();

        Assert.Null(message.Delivery);
        Assert.Equal("abc", message.ProviderMessageId);
    }

    [Fact]
    public void Applying_a_state_records_the_state_detail_and_time()
    {
        var message = Sent();

        var applied = message.ApplyDelivery(DeliveryState.Delivered, "250 OK", Now.AddMinutes(1));

        Assert.True(applied);
        Assert.Equal(DeliveryState.Delivered, message.Delivery);
        Assert.Equal("250 OK", message.DeliveryDetail);
        Assert.Equal(Now.AddMinutes(1), message.DeliveryUpdatedAt);
    }

    [Fact]
    public void A_lower_state_is_ignored_and_changes_nothing()
    {
        var message = Sent();
        message.ApplyDelivery(DeliveryState.HardBounced, "mailbox does not exist", Now.AddMinutes(1));

        var applied = message.ApplyDelivery(DeliveryState.Delivered, "250 OK", Now.AddMinutes(2));

        Assert.False(applied);
        Assert.Equal(DeliveryState.HardBounced, message.Delivery);
        Assert.Equal("mailbox does not exist", message.DeliveryDetail);
        Assert.Equal(Now.AddMinutes(1), message.DeliveryUpdatedAt);
    }

    [Fact]
    public void A_higher_state_replaces_a_lower_one()
    {
        var message = Sent();
        message.ApplyDelivery(DeliveryState.Delivered, null, Now);

        Assert.True(message.ApplyDelivery(DeliveryState.Complained, "marked as spam", Now.AddHours(1)));

        Assert.Equal(DeliveryState.Complained, message.Delivery);
    }

    [Fact]
    public void The_detail_is_shortened_to_500_characters()
    {
        var message = Sent();

        message.ApplyDelivery(DeliveryState.SoftBounced, new string('x', 900), Now);

        Assert.Equal(500, message.DeliveryDetail!.Length);
    }
}
