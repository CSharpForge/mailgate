namespace Mailgate.Core.Queue;

/// <summary>
/// Runs a job after <c>firstDelay</c>, then every <c>interval</c>; a run that throws is reported and the next one comes after
/// <c>retryDelay</c> instead. Ends quietly when the token is cancelled.
/// </summary>
public sealed class PeriodicLoop(
    Func<CancellationToken, Task> run,
    TimeSpan firstDelay,
    TimeSpan interval,
    TimeSpan retryDelay,
    IDelayer delayer,
    Action<Exception> onError)
{
    public async Task RunAsync(CancellationToken ct)
    {
        var wait = firstDelay;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await delayer.DelayAsync(wait, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }

            wait = interval;
            try
            {
                await run(ct);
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
        }
    }
}
