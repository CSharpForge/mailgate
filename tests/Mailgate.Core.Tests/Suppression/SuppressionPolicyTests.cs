using Mailgate.Core.Delivery;
using Mailgate.Core.Suppression;

namespace Mailgate.Core.Tests.Suppression;

public class SuppressionPolicyTests
{
    [Theory]
    [InlineData(DeliveryEventKind.HardBounce, SuppressionReason.HardBounce)]
    [InlineData(DeliveryEventKind.InvalidAddress, SuppressionReason.InvalidAddress)]
    [InlineData(DeliveryEventKind.Complaint, SuppressionReason.Complaint)]
    [InlineData(DeliveryEventKind.Unsubscribed, SuppressionReason.Unsubscribe)]
    public void These_events_suppress_the_address(DeliveryEventKind kind, SuppressionReason expected)
    {
        Assert.Equal(expected, SuppressionPolicy.ReasonFor(kind));
    }

    [Theory]
    [InlineData(DeliveryEventKind.Delivered)]
    [InlineData(DeliveryEventKind.Deferred)]
    [InlineData(DeliveryEventKind.SoftBounce)]
    [InlineData(DeliveryEventKind.Blocked)]
    public void These_events_do_not_suppress_the_address(DeliveryEventKind kind)
    {
        Assert.Null(SuppressionPolicy.ReasonFor(kind));
    }

    [Fact]
    public void Every_event_kind_has_an_explicit_decision()
    {
        // Guards against a new kind being added without deciding whether it suppresses.
        foreach (var kind in Enum.GetValues<DeliveryEventKind>())
        {
            _ = SuppressionPolicy.ReasonFor(kind);
        }
    }
}
