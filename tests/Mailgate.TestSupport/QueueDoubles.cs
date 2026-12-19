using Mailgate.Core.Queue;

namespace Mailgate.TestSupport;

/// <summary>A work queue that keeps messages in a list. Claims the oldest due message, like the real store must. Thread-safe.</summary>
public sealed class InMemoryWorkQueue : IMessageEnqueuer, IMessageWorkQueue, IMessageReader, IMessageRetention
{
    private readonly object _gate = new();

    /// <summary>Lock shared with other in-memory doubles that touch the same messages.</summary>
    public object Gate => _gate;

    /// <summary>The stored messages. Read it after the activity has settled.</summary>
    public List<QueuedMessage> Messages { get; } = [];

    public Task EnqueueAsync(QueuedMessage message, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (message.IdempotencyKey is not null && Messages.Any(m => m.SiteId == message.SiteId && m.IdempotencyKey == message.IdempotencyKey))
            {
                throw new DuplicateIdempotencyKeyException(message.SiteId, message.IdempotencyKey);
            }

            Messages.Add(message);
        }

        return Task.CompletedTask;
    }

    public Task<QueuedMessage?> ClaimNextAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var next = Messages
                .Where(m => m.Status == MessageStatus.Queued && m.NextAttemptAt <= now)
                .OrderBy(m => m.NextAttemptAt)
                .FirstOrDefault();
            next?.MarkSending();
            return Task.FromResult(next);
        }
    }

    public Task<QueuedMessage?> GetAsync(Guid id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(Messages.FirstOrDefault(m => m.Id == id));
        }
    }

    public Task<QueuedMessage?> FindByIdempotencyKeyAsync(string siteId, string key, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(Messages.FirstOrDefault(m => m.SiteId == siteId && m.IdempotencyKey == key));
        }
    }

    public Task MarkSentAsync(Guid id, string provider, DateTimeOffset at, string? providerMessageId = null, CancellationToken ct = default) =>
        Update(id, m => m.MarkSent(provider, at, providerMessageId));

    public Task MarkSentAsync(Guid id, string provider, DateTimeOffset at, string? providerMessageId, IReadOnlyDictionary<string, string>? recipientIds, CancellationToken ct = default) =>
        Update(id, m => m.MarkSent(provider, at, providerMessageId, recipientIds));

    public Task MarkRecipientsSuppressedAsync(Guid id, IReadOnlyCollection<int> positions, CancellationToken ct = default) =>
        Update(id, m =>
        {
            foreach (var recipient in m.Recipients.Where(r => positions.Contains(r.Position)))
            {
                recipient.MarkSuppressed();
            }
        });

    public Task RescheduleAsync(Guid id, DateTimeOffset nextAttemptAt, int attempts, string? error, CancellationToken ct = default) =>
        Update(id, m => m.Reschedule(nextAttemptAt, attempts, error));

    public Task MarkSuppressedAsync(Guid id, string detail, DateTimeOffset at, CancellationToken ct = default) =>
        Update(id, m => m.MarkSuppressed(detail, at));

    public Task MarkFailedAsync(Guid id, int attempts, string error, DateTimeOffset at, CancellationToken ct = default) =>
        Update(id, m => m.MarkFailed(attempts, error, at));

    /// <summary>When set, the clean-up fails with this exception (to test that a failure is survived).</summary>
    public Exception? FailRetentionWith { get; set; }

    public Task<int> EraseContentAsync(DateTimeOffset finishedAtOrBefore, CancellationToken ct = default)
    {
        if (FailRetentionWith is not null)
        {
            throw FailRetentionWith;
        }

        lock (_gate)
        {
            return Task.FromResult(Messages.Count(m => m.IsFinished && m.FinishedAt <= finishedAtOrBefore && m.EraseContent()));
        }
    }

    public Task<int> DeleteAsync(DateTimeOffset finishedAtOrBefore, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(Messages.RemoveAll(m => m.IsFinished && m.FinishedAt <= finishedAtOrBefore));
        }
    }

    private Task Update(Guid id, Action<QueuedMessage> change)
    {
        lock (_gate)
        {
            change(Messages.Single(m => m.Id == id));
        }

        return Task.CompletedTask;
    }
}

/// <summary>A provider that returns scripted results in order (then Sent) and records every message it was given. Thread-safe.</summary>
public sealed class ScriptedProvider(string name, params SendResult[] results) : IEmailProvider
{
    private readonly object _gate = new();
    private readonly Queue<SendResult> _results = new(results);
    private readonly List<OutgoingEmail> _received = [];

    public string Name { get; } = name;

    public Exception? ThrowInstead { get; init; }

    public IReadOnlyList<OutgoingEmail> Received
    {
        get
        {
            lock (_gate)
            {
                return _received.ToList();
            }
        }
    }

    /// <summary>Script one more result for an upcoming send.</summary>
    public void Enqueue(SendResult result)
    {
        lock (_gate)
        {
            _results.Enqueue(result);
        }
    }

    public Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _received.Add(email);
            if (ThrowInstead is not null)
            {
                throw ThrowInstead;
            }

            return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : SendResult.Sent());
        }
    }
}
