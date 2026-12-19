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

    /// <summary>Sent, with the id the provider gave each address when it gives one per recipient (DLV-009).</summary>
    Task MarkSentAsync(Guid id, string provider, DateTimeOffset at, string? providerMessageId, IReadOnlyDictionary<string, string>? recipientIds, CancellationToken ct = default) =>
        MarkSentAsync(id, provider, at, providerMessageId, ct);

    /// <summary>Marks recipients (by position) that were found suppressed right before sending (SUP-008).</summary>
    Task MarkRecipientsSuppressedAsync(Guid id, IReadOnlyCollection<int> positions, CancellationToken ct = default) => Task.CompletedTask;

    Task RescheduleAsync(Guid id, DateTimeOffset nextAttemptAt, int attempts, string? error, CancellationToken ct = default);

    Task MarkFailedAsync(Guid id, int attempts, string error, DateTimeOffset at, CancellationToken ct = default);

    /// <summary>The recipient is suppressed: end the message without sending.</summary>
    Task MarkSuppressedAsync(Guid id, string detail, DateTimeOffset at, CancellationToken ct = default);
}
