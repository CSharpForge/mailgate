using Mailgate.Core.Queue;
using Mailgate.TestSupport;

namespace Mailgate.Core.Tests.Queue;

/// <summary>ADM-060 to ADM-063 and ADM-065: the job that erases message content and deletes old messages.</summary>
public class RetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryWorkQueue _queue = new();
    private readonly FakeTime _time = new(Now);

    private RetentionJob Job(int content = 7, int rows = 90) => new(_queue, TimeSpan.FromDays(content), TimeSpan.FromDays(rows), _time);

    private QueuedMessage Add(MessageStatus status, double finishedDaysAgo)
    {
        var message = QueuedMessage.Create("site-a", new OutgoingEmail("a@example.test", "Name", null, "Subject", "<p>x</p>", "x"), Now.AddDays(-200));
        var at = Now.AddDays(-finishedDaysAgo);
        switch (status)
        {
            case MessageStatus.Sent: message.MarkSent("brevo", at); break;
            case MessageStatus.Failed: message.MarkFailed(3, "x", at); break;
            case MessageStatus.Suppressed: message.MarkSuppressed("listed", at); break;
            case MessageStatus.Sending: message.MarkSending(); break;
        }

        _queue.Messages.Add(message);
        return message;
    }

    [Theory]
    [InlineData(MessageStatus.Sent)]
    [InlineData(MessageStatus.Failed)]
    [InlineData(MessageStatus.Suppressed)]
    public async Task Content_is_blanked_once_the_content_period_has_passed_and_the_rest_is_kept(MessageStatus status)
    {
        var message = Add(status, finishedDaysAgo: 8);

        var result = await Job().RunOnceAsync();

        Assert.Equal(new RetentionResult(1, 0), result);
        Assert.Equal(("", null, null), (message.Email.Subject, message.Email.HtmlBody, message.Email.TextBody));
        Assert.Equal(("a@example.test", status), (message.Email.To, message.Status));
    }

    [Fact]
    public async Task A_message_that_finished_less_than_the_content_period_ago_is_left_alone()
    {
        var message = Add(MessageStatus.Sent, finishedDaysAgo: 6.9);

        var result = await Job().RunOnceAsync();

        Assert.Equal(new RetentionResult(0, 0), result);
        Assert.Equal("Subject", message.Email.Subject);
    }

    [Fact]
    public async Task A_message_is_deleted_once_the_row_period_has_passed()
    {
        var old = Add(MessageStatus.Sent, finishedDaysAgo: 91);
        var young = Add(MessageStatus.Sent, finishedDaysAgo: 89);

        var result = await Job().RunOnceAsync();

        Assert.Equal(new RetentionResult(1, 1), result);
        Assert.DoesNotContain(old, _queue.Messages);
        Assert.Contains(young, _queue.Messages);
    }

    [Fact]
    public async Task Queued_and_sending_messages_are_never_touched_whatever_their_age()
    {
        var queued = Add(MessageStatus.Queued, 0);
        var sending = Add(MessageStatus.Sending, 0);

        var result = await Job().RunOnceAsync();

        Assert.Equal(new RetentionResult(0, 0), result);
        Assert.Equal([queued, sending], _queue.Messages);
        Assert.Equal("Subject", queued.Email.Subject);
        Assert.Equal("Subject", sending.Email.Subject);
    }

    [Fact]
    public async Task Running_again_blanks_nothing_more()
    {
        Add(MessageStatus.Sent, 8);
        await Job().RunOnceAsync();

        Assert.Equal(new RetentionResult(0, 0), await Job().RunOnceAsync());
    }

    [Fact]
    public async Task The_periods_are_the_ones_given()
    {
        var message = Add(MessageStatus.Sent, finishedDaysAgo: 3);

        Assert.Equal(new RetentionResult(1, 0), await Job(content: 2, rows: 10).RunOnceAsync());
        Assert.Equal("", message.Email.Subject);
        Assert.Equal(new RetentionResult(0, 1), await Job(content: 1, rows: 3).RunOnceAsync());
        Assert.Empty(_queue.Messages);
    }

    [Fact]
    public void A_period_below_one_day_or_rows_kept_less_than_content_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Job(content: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Job(rows: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Job(content: 10, rows: 9));
        _ = Job(content: 5, rows: 5);
    }
}

public class RetentionLoopTests
{
    private sealed class ScriptedJob(CancellationTokenSource cts, params object[] outcomes) : IRetentionJob
    {
        private readonly Queue<object> _outcomes = new(outcomes);

        public int Runs { get; private set; }

        public Task<RetentionResult> RunOnceAsync(CancellationToken ct = default)
        {
            Runs++;
            if (_outcomes.Count == 0)
            {
                cts.Cancel();
                return Task.FromResult(new RetentionResult(0, 0));
            }

            var next = _outcomes.Dequeue();
            return next is Exception ex ? throw ex : Task.FromResult((RetentionResult)next);
        }
    }

    private sealed class RecordingDelayer : IDelayer
    {
        public List<TimeSpan> Delays { get; } = [];

        public Task DelayAsync(TimeSpan delay, CancellationToken ct = default)
        {
            Delays.Add(delay);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Runs_at_once_then_waits_the_interval_between_runs_and_reports_each_result()
    {
        using var cts = new CancellationTokenSource();
        var job = new ScriptedJob(cts, new RetentionResult(2, 1), new RetentionResult(0, 0));
        var delayer = new RecordingDelayer();
        var results = new List<RetentionResult>();

        await new RetentionLoop(job, TimeSpan.FromHours(24), TimeSpan.FromHours(1), delayer, results.Add, _ => { }).RunAsync(cts.Token);

        Assert.Equal(3, job.Runs);
        Assert.Equal([new RetentionResult(2, 1), new RetentionResult(0, 0), new RetentionResult(0, 0)], results);
        Assert.Equal([TimeSpan.FromHours(24), TimeSpan.FromHours(24)], delayer.Delays);
    }

    [Fact]
    public async Task A_failed_run_is_reported_and_tried_again_after_the_shorter_retry_delay()
    {
        using var cts = new CancellationTokenSource();
        var failure = new InvalidOperationException("database down");
        var job = new ScriptedJob(cts, failure, new RetentionResult(1, 0));
        var delayer = new RecordingDelayer();
        var errors = new List<Exception>();

        await new RetentionLoop(job, TimeSpan.FromHours(24), TimeSpan.FromHours(1), delayer, _ => { }, errors.Add).RunAsync(cts.Token);

        Assert.Same(failure, Assert.Single(errors));
        Assert.Equal([TimeSpan.FromHours(1), TimeSpan.FromHours(24)], delayer.Delays);
    }

    [Fact]
    public async Task Stops_quietly_when_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var job = new ScriptedJob(cts);

        await new RetentionLoop(job, TimeSpan.FromHours(24), TimeSpan.FromHours(1), new RecordingDelayer(), _ => { }, _ => throw new Xunit.Sdk.XunitException("no error expected")).RunAsync(cts.Token);

        Assert.Equal(0, job.Runs);
    }
}
