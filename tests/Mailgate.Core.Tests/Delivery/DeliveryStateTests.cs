using Mailgate.Core.Delivery;

namespace Mailgate.Core.Tests.Delivery;

public class DeliveryStateTests
{
    private static readonly DeliveryState[] InOrder =
    [
        DeliveryState.Deferred,
        DeliveryState.SoftBounced,
        DeliveryState.Delivered,
        DeliveryState.Blocked,
        DeliveryState.HardBounced,
        DeliveryState.Complained,
        DeliveryState.Unsubscribed,
    ];

    [Fact]
    public void A_message_with_no_state_accepts_any_state()
    {
        foreach (var state in InOrder)
        {
            Assert.True(DeliveryStates.Supersedes(state, null));
        }
    }

    [Fact]
    public void A_state_replaces_itself_and_every_lower_state_but_never_a_higher_one()
    {
        for (var incoming = 0; incoming < InOrder.Length; incoming++)
        {
            for (var current = 0; current < InOrder.Length; current++)
            {
                Assert.Equal(incoming >= current, DeliveryStates.Supersedes(InOrder[incoming], InOrder[current]));
            }
        }
    }

    [Fact]
    public void A_late_bounce_beats_delivered_but_a_late_delivered_does_not_beat_a_bounce()
    {
        Assert.True(DeliveryStates.Supersedes(DeliveryState.HardBounced, DeliveryState.Delivered));
        Assert.False(DeliveryStates.Supersedes(DeliveryState.Delivered, DeliveryState.HardBounced));
        Assert.False(DeliveryStates.Supersedes(DeliveryState.Deferred, DeliveryState.Delivered));
    }
}
