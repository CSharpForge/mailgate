namespace Mailgate.Core.Queue;

/// <summary>How many messages one run blanked and how many it deleted. Counts only: nothing about any message.</summary>
public sealed record RetentionResult(int Blanked, int Deleted);

/// <summary>Where old messages are cleaned up. Only messages in a final state (Sent, Failed, Suppressed) are ever touched.</summary>
public interface IMessageRetention
{
    /// <summary>
    /// Blanks the subject, HTML body and text body of messages that reached a final state at or before the given time and still hold some
    /// content. Says how many it blanked.
    /// </summary>
    Task<int> EraseContentAsync(DateTimeOffset finishedAtOrBefore, CancellationToken ct = default);

    /// <summary>Deletes messages that reached a final state at or before the given time. Says how many.</summary>
    Task<int> DeleteAsync(DateTimeOffset finishedAtOrBefore, CancellationToken ct = default);
}

public interface IRetentionJob
{
    Task<RetentionResult> RunOnceAsync(CancellationToken ct = default);
}

/// <summary>One clean-up: delete what is past the row period, then blank the content of what is past the content period (ADM-061 to ADM-063).</summary>
public sealed class RetentionJob : IRetentionJob
{
    private readonly IMessageRetention _store;
    private readonly TimeSpan _contentAge;
    private readonly TimeSpan _rowAge;
    private readonly TimeProvider _time;

    public RetentionJob(IMessageRetention store, TimeSpan contentAge, TimeSpan rowAge, TimeProvider time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(contentAge, TimeSpan.FromDays(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(rowAge, contentAge);
        _store = store;
        _contentAge = contentAge;
        _rowAge = rowAge;
        _time = time;
    }

    public async Task<RetentionResult> RunOnceAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();

        // Deleting first means a message that is due for both is only deleted, not blanked and then deleted.
        var deleted = await _store.DeleteAsync(now - _rowAge, ct);
        var blanked = await _store.EraseContentAsync(now - _contentAge, ct);
        return new RetentionResult(blanked, deleted);
    }
}

/// <summary>Runs the job at once and then every interval, until cancelled. A failed run is reported and tried again after the shorter retry delay (ADM-060).</summary>
public sealed class RetentionLoop(
    IRetentionJob job,
    TimeSpan interval,
    TimeSpan retryDelay,
    IDelayer delayer,
    Action<RetentionResult> onResult,
    Action<Exception> onError)
{
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = interval;
            try
            {
                onResult(await job.RunOnceAsync(ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                onError(ex);
                wait = retryDelay;
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await delayer.DelayAsync(wait, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
