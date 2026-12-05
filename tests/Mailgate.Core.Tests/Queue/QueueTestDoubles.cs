using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Queue;

/// <summary>A work queue that keeps messages in a list. Claims the oldest due message, like the real store must.</summary>
internal sealed class InMemoryWorkQueue : IMessageEnqueuer, IMessageWorkQueue
{
    public List<QueuedMessage> Messages { get; } = [];

    public Task EnqueueAsync(QueuedMessage message, CancellationToken ct = default)
    {
        Messages.Add(message);
        return Task.CompletedTask;
    }

    public Task<QueuedMessage?> ClaimNextAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var next = Messages
            .Where(m => m.Status == MessageStatus.Queued && m.NextAttemptAt <= now)
            .OrderBy(m => m.NextAttemptAt)
            .FirstOrDefault();
        next?.MarkSending();
        return Task.FromResult(next);
    }

    public Task MarkSentAsync(Guid id, string provider, DateTimeOffset at, CancellationToken ct = default)
    {
        Find(id).MarkSent(provider, at);
        return Task.CompletedTask;
    }

    public Task RescheduleAsync(Guid id, DateTimeOffset nextAttemptAt, int attempts, string? error, CancellationToken ct = default)
    {
        Find(id).Reschedule(nextAttemptAt, attempts, error);
        return Task.CompletedTask;
    }

    public Task MarkFailedAsync(Guid id, int attempts, string error, CancellationToken ct = default)
    {
        Find(id).MarkFailed(attempts, error);
        return Task.CompletedTask;
    }

    private QueuedMessage Find(Guid id) => Messages.Single(m => m.Id == id);
}

/// <summary>A provider that returns scripted results in order and records every message it was given.</summary>
internal sealed class ScriptedProvider(string name, params SendResult[] results) : IEmailProvider
{
    private readonly Queue<SendResult> _results = new(results);

    public string Name { get; } = name;

    public Exception? ThrowInstead { get; init; }

    public List<OutgoingEmail> Received { get; } = [];

    public Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        Received.Add(email);
        if (ThrowInstead is not null)
        {
            throw ThrowInstead;
        }

        return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : SendResult.Sent());
    }
}
