using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Queue;

public class DispatchLoopTests
{
    private static readonly DispatchLoopOptions Options = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));

    private readonly RecordingDelayer _delayer = new();
    private readonly List<Exception> _errors = [];
    private readonly CancellationTokenSource _cts = new();

    private DispatchLoop Create(ScriptedDispatcher dispatcher) =>
        new(dispatcher, Options, _delayer, _errors.Add);

    [Fact]
    public async Task Does_not_wait_between_messages_while_there_is_work()
    {
        var dispatcher = new ScriptedDispatcher(_cts, DispatchResult.Sent, DispatchResult.Retrying, DispatchResult.Failed, DispatchResult.WaitingForQuota);

        await Create(dispatcher).RunAsync(_cts.Token);

        Assert.Equal(5, dispatcher.Calls); // four messages, then the call that cancelled
        Assert.Empty(_delayer.Delays);
    }

    [Fact]
    public async Task Waits_the_idle_delay_when_nothing_is_due()
    {
        var dispatcher = new ScriptedDispatcher(_cts, DispatchResult.Idle, DispatchResult.Sent, DispatchResult.Idle);

        await Create(dispatcher).RunAsync(_cts.Token);

        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], _delayer.Delays);
    }

    [Fact]
    public async Task Reports_an_unexpected_error_waits_the_error_delay_and_keeps_running()
    {
        var failure = new InvalidOperationException("database down");
        var dispatcher = new ScriptedDispatcher(_cts, failure, DispatchResult.Sent);

        await Create(dispatcher).RunAsync(_cts.Token);

        Assert.Same(failure, Assert.Single(_errors));
        Assert.Equal([TimeSpan.FromSeconds(10)], _delayer.Delays);
        Assert.Equal(3, dispatcher.Calls); // the error, the send, and the call that cancelled
    }

    [Fact]
    public async Task Stops_on_cancellation_without_reporting_an_error()
    {
        await _cts.CancelAsync();
        var dispatcher = new ScriptedDispatcher(_cts);

        await Create(dispatcher).RunAsync(_cts.Token);

        Assert.Empty(_errors);
        Assert.Equal(0, dispatcher.Calls);
    }

    [Fact]
    public async Task Cancelling_while_waiting_ends_the_loop_cleanly()
    {
        var dispatcher = new ScriptedDispatcher(_cts, DispatchResult.Idle, DispatchResult.Idle);
        _delayer.CancelOnFirstDelay = _cts;

        await Create(dispatcher).RunAsync(_cts.Token);

        Assert.Empty(_errors);
        Assert.Equal(1, dispatcher.Calls);
    }

    [Fact]
    public void Rejects_non_positive_delays()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DispatchLoopOptions(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DispatchLoopOptions(TimeSpan.FromSeconds(1), TimeSpan.Zero));
    }
}

/// <summary>Returns scripted results (or throws scripted exceptions), then cancels the loop.</summary>
internal sealed class ScriptedDispatcher : IMessageDispatcher
{
    private readonly CancellationTokenSource _cts;
    private readonly Queue<object> _script;

    public ScriptedDispatcher(CancellationTokenSource cts, params object[] script)
    {
        _cts = cts;
        _script = new Queue<object>(script);
    }

    public int Calls { get; private set; }

    public Task<DispatchResult> ProcessNextAsync(CancellationToken ct = default)
    {
        Calls++;
        if (_script.Count == 0)
        {
            _cts.Cancel();
            throw new OperationCanceledException(ct);
        }

        return _script.Dequeue() switch
        {
            Exception ex => throw ex,
            DispatchResult result => Task.FromResult(result),
            _ => throw new InvalidOperationException("Bad script entry."),
        };
    }
}

internal sealed class RecordingDelayer : IDelayer
{
    public List<TimeSpan> Delays { get; } = [];

    public CancellationTokenSource? CancelOnFirstDelay { get; set; }

    public Task DelayAsync(TimeSpan delay, CancellationToken ct = default)
    {
        Delays.Add(delay);
        CancelOnFirstDelay?.Cancel();
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}
