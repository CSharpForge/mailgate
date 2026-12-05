namespace Mailgate.Core.Queue;

/// <summary>What the API needs from the queue: put a message in.</summary>
public interface IMessageEnqueuer
{
    Task EnqueueAsync(QueuedMessage message, CancellationToken ct = default);
}

/// <summary>What the dispatcher needs from the queue: take the next due message and record what happened to it.</summary>
public interface IMessageWorkQueue
{
    /// <summary>Takes the oldest due message and marks it Sending so no other worker takes it. Null when none is due.</summary>
    Task<QueuedMessage?> ClaimNextAsync(DateTimeOffset now, CancellationToken ct = default);

    Task MarkSentAsync(Guid id, string provider, DateTimeOffset at, string? providerMessageId = null, CancellationToken ct = default);

    Task RescheduleAsync(Guid id, DateTimeOffset nextAttemptAt, int attempts, string? error, CancellationToken ct = default);

    Task MarkFailedAsync(Guid id, int attempts, string error, DateTimeOffset at, CancellationToken ct = default);

    /// <summary>The recipient is suppressed: end the message without sending.</summary>
    Task MarkSuppressedAsync(Guid id, string detail, DateTimeOffset at, CancellationToken ct = default);
}
