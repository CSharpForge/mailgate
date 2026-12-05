namespace Mailgate.Core.Admin;

/// <summary>
/// Counts failed attempts per caller (for example per address) in a sliding window and says when a caller has used up its allowance.
/// A failure that arrives while the caller is already blocked is not counted, so the block always ends one window after the last
/// counted failure. Thread-safe. Held in memory only: a restart forgets it.
/// </summary>
public sealed class AttemptLimiter
{
    private readonly int _maxFailures;
    private readonly TimeSpan _window;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _failures = [];

    public AttemptLimiter(int maxFailures, TimeSpan window, TimeProvider time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFailures, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        _maxFailures = maxFailures;
        _window = window;
        _time = time;
    }

    public bool IsBlocked(string caller)
    {
        lock (_gate)
        {
            return Prune(caller, _time.GetUtcNow()) >= _maxFailures;
        }
    }

    public void RecordFailure(string caller)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (Prune(caller, now) >= _maxFailures)
            {
                return;
            }

            if (!_failures.TryGetValue(caller, out var queue))
            {
                queue = new Queue<DateTimeOffset>();
                _failures[caller] = queue;
            }

            queue.Enqueue(now);
        }
    }

    public void Clear(string caller)
    {
        lock (_gate)
        {
            _failures.Remove(caller);
        }
    }

    /// <summary>Drops the caller's failures that are older than the window and returns how many are left. Caller holds the lock.</summary>
    private int Prune(string caller, DateTimeOffset now)
    {
        if (!_failures.TryGetValue(caller, out var queue))
        {
            return 0;
        }

        while (queue.Count > 0 && queue.Peek() + _window <= now)
        {
            queue.Dequeue();
        }

        if (queue.Count == 0)
        {
            _failures.Remove(caller);
        }

        return queue.Count;
    }
}
