namespace Mailgate.Core.Queue;

public enum MessageStatus
{
    Queued,
    Sending,
    Sent,
    Failed,

    /// <summary>Not sent: the recipient is on the suppression list.</summary>
    Suppressed,
}
