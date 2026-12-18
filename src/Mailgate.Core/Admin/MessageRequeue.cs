using Mailgate.Core.Queue;

namespace Mailgate.Core.Admin;

/// <summary>Puts failed messages back into the queue (queue.md QUE-031, QUE-032).</summary>
public interface IMessageRequeue
{
    /// <summary>Puts the message back when <see cref="QueuedMessage.CanRequeue"/> allows it; false, changing nothing, otherwise.</summary>
    Task<bool> RequeueAsync(Guid id, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>Puts back, oldest first, at most <paramref name="max"/> messages that match <paramref name="query"/> and may go back; returns how many.</summary>
    Task<int> RequeueFailedAsync(MessageLogQuery query, int max, DateTimeOffset now, CancellationToken ct = default);
}

/// <summary>What sending again did: how many messages went back, or why none did.</summary>
public sealed record RequeueResult(bool Succeeded, int Count, string? Error = null);

/// <summary>Sending failed messages again from the message log (admin.md ADM-075, ADM-076), audited.</summary>
public sealed class MessageRequeueAdmin(IMessageRequeue store, IAuditLog audit, TimeProvider time)
{
    public const int MaxAtOnce = 500;

    public async Task<RequeueResult> RequeueAsync(Guid id, string caller, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        if (!await store.RequeueAsync(id, now, ct))
        {
            return new RequeueResult(false, 0, "That message cannot be sent again: only a failed message that is not a test and whose content is still stored can.");
        }

        await audit.AppendAsync(AuditEntry.Create(now, "message.requeued", id.ToString(), caller), ct);
        return new RequeueResult(true, 1);
    }

    /// <summary>Every failed message that matches the filters, whatever status they name, at most <see cref="MaxAtOnce"/>.</summary>
    public async Task<RequeueResult> RequeueFailedAsync(MessageLogQuery query, bool confirmed, string caller, CancellationToken ct = default)
    {
        if (!confirmed)
        {
            return new RequeueResult(false, 0, "Tick the confirmation to send these messages again.");
        }

        var now = time.GetUtcNow();
        var count = await store.RequeueFailedAsync(query with { Status = MessageStatus.Failed }, MaxAtOnce, now, ct);
        if (count > 0)
        {
            await audit.AppendAsync(AuditEntry.Create(now, "message.requeued-bulk", count.ToString(System.Globalization.CultureInfo.InvariantCulture), caller), ct);
        }

        return new RequeueResult(true, count);
    }
}
