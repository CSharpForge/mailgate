namespace Mailgate.Core.Queue;

public enum MessageStatus
{
    Queued,
    Sending,
    Sent,
    Failed,
}
