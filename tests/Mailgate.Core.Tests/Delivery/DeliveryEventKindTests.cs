using Mailgate.Core.Delivery;

namespace Mailgate.Core.Tests.Delivery;

public class DeliveryEventKindTests
{
    [Theory]
    [InlineData(DeliveryEventKind.Delivered, DeliveryState.Delivered)]
    [InlineData(DeliveryEventKind.Deferred, DeliveryState.Deferred)]
    [InlineData(DeliveryEventKind.SoftBounce, DeliveryState.SoftBounced)]
    [InlineData(DeliveryEventKind.HardBounce, DeliveryState.HardBounced)]
    [InlineData(DeliveryEventKind.InvalidAddress, DeliveryState.HardBounced)]
    [InlineData(DeliveryEventKind.Blocked, DeliveryState.Blocked)]
    [InlineData(DeliveryEventKind.Complaint, DeliveryState.Complained)]
    [InlineData(DeliveryEventKind.Unsubscribed, DeliveryState.Unsubscribed)]
    public void Each_kind_maps_to_one_delivery_state(DeliveryEventKind kind, DeliveryState expected)
    {
        Assert.Equal(expected, kind.ToState());
    }
}
