namespace Mailgate.Core.Queue;

/// <summary>How long to wait after each failed attempt (doubling, capped) and how many attempts are allowed.</summary>
public sealed class RetryPolicy
{
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly int _maxAttempts;

    public RetryPolicy(TimeSpan baseDelay, TimeSpan maxDelay, int maxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(baseDelay, TimeSpan.Zero);
        if (maxDelay < baseDelay)
        {
            throw new ArgumentException("The maximum delay must not be below the base delay.", nameof(maxDelay));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        _baseDelay = baseDelay;
        _maxDelay = maxDelay;
        _maxAttempts = maxAttempts;
    }

    /// <summary>The wait after the given number of failed attempts (1 = first failure).</summary>
    public TimeSpan DelayAfter(int attempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);

        // Stop doubling once the cap is reached; this also avoids overflow for large attempt counts.
        var delay = _baseDelay;
        for (var i = 1; i < attempts; i++)
        {
            delay += delay;
            if (delay >= _maxDelay)
            {
                return _maxDelay;
            }
        }

        return delay > _maxDelay ? _maxDelay : delay;
    }

    public bool IsExhausted(int attempts) => attempts >= _maxAttempts;
}
