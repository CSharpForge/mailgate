namespace Mailgate.Core.Queue;

/// <summary>Processes the next due message. Implemented by <see cref="MessageDispatcher"/>.</summary>
public interface IMessageDispatcher
{
    Task<DispatchResult> ProcessNextAsync(CancellationToken ct = default);
}

/// <summary>Waits. A seam so the loop can be tested without real time.</summary>
public interface IDelayer
{
    Task DelayAsync(TimeSpan delay, CancellationToken ct = default);
}

public sealed class TaskDelayer : IDelayer
{
    public Task DelayAsync(TimeSpan delay, CancellationToken ct = default) => Task.Delay(delay, ct);
}

/// <summary>How long the loop waits when nothing is due and after an unexpected error.</summary>
public sealed record DispatchLoopOptions
{
    public DispatchLoopOptions(TimeSpan idleDelay, TimeSpan errorDelay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(idleDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(errorDelay, TimeSpan.Zero);
        IdleDelay = idleDelay;
        ErrorDelay = errorDelay;
    }

    public TimeSpan IdleDelay { get; }

    public TimeSpan ErrorDelay { get; }
}

/// <summary>Keeps asking the dispatcher for work until cancelled, waiting only when idle or after an error.</summary>
public sealed class DispatchLoop(
    IMessageDispatcher dispatcher,
    DispatchLoopOptions options,
    IDelayer delayer,
    Action<Exception> onError)
{
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await dispatcher.ProcessNextAsync(ct);
                if (result == DispatchResult.Idle)
                {
                    await delayer.DelayAsync(options.IdleDelay, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                onError(ex);
                try
                {
                    await delayer.DelayAsync(options.ErrorDelay, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }
}
