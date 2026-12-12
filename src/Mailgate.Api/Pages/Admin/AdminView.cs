using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Core.Suppression;

namespace Mailgate.Api.Pages.Admin;

/// <summary>Small display rules shared by the admin pages: which badge a state gets, and plain-English counts.</summary>
public static class AdminView
{
    public static string StatusBadge(MessageStatus status) => status switch
    {
        MessageStatus.Sent => "badge badge-ok",
        MessageStatus.Failed => "badge badge-bad",
        MessageStatus.Suppressed => "badge badge-warn",
        MessageStatus.Sending => "badge badge-info",
        _ => "badge",
    };

    public static string DeliveryBadge(DeliveryState state) => state switch
    {
        DeliveryState.Delivered => "badge badge-ok",
        DeliveryState.Deferred or DeliveryState.SoftBounced => "badge badge-warn",
        _ => "badge badge-bad",
    };

    public static string ReasonBadge(SuppressionReason reason) => reason switch
    {
        SuppressionReason.Manual => "badge",
        SuppressionReason.Unsubscribe => "badge badge-info",
        _ => "badge badge-bad",
    };

    /// <summary>"1 message", "3 messages".</summary>
    public static string Count(int n, string one, string many) => $"{n:N0} {(n == 1 ? one : many)}";

    /// <summary>The first block of an id: enough to tell messages apart at a glance. The full id is in the row and its title.</summary>
    public static string ShortId(Guid id) => id.ToString()[..8];
}
