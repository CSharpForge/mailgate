using System.Threading.Channels;

namespace Mailgate.Core.Alerts;

/// <summary>
/// The alert sink (alerts.md): a bounded in-memory queue (ALR-007), one throttle shared by all channels (ALR-006), and a snapshot of the
/// enabled channels' senders rebuilt by <see cref="RefreshAsync"/> after every change on the Alerts page (ALR-001). A channel whose
/// other end is gone stops until it is edited or mailgate restarts (ALR-009); one whose target cannot be decrypted is skipped (ALR-012).
/// </summary>
public sealed class AlertHub : IAlertSink
{
    public const int Capacity = 100;

    private readonly IAlertChannelStore _store;
    private readonly IReadOnlyDictionary<string, IAlertChannelType> _types;
    private readonly AlertThrottle _throttle;
    private readonly Channel<Alert> _queue;
    private readonly object _gate = new();
    private readonly HashSet<int> _gone = [];
    private IReadOnlyList<(AlertChannel Channel, IAlertSender Sender)> _active = [];
    private IReadOnlyDictionary<int, string> _problems = new Dictionary<int, string>();
    private int _dropped;

    public AlertHub(IAlertChannelStore store, IEnumerable<IAlertChannelType> types, TimeProvider time)
    {
        _store = store;
        _types = types.ToDictionary(t => t.Type, StringComparer.OrdinalIgnoreCase);
        _throttle = new AlertThrottle(time, AlertThrottle.DefaultWindow);

        // With DropWrite, TryWrite reports success even when the alert is dropped; the callback is what counts it.
        _queue = Channel.CreateBounded<Alert>(
            new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropWrite },
            _ => Interlocked.Increment(ref _dropped));
    }

    public bool Enabled
    {
        get
        {
            lock (_gate)
            {
                return _active.Any(a => !_gone.Contains(a.Channel.Id));
            }
        }
    }

    public int Dropped => Volatile.Read(ref _dropped);

    /// <summary>Why a channel is not posted to, by channel id: unreadable target, unknown type, or gone at the other end.</summary>
    public IReadOnlyDictionary<int, string> Problems
    {
        get
        {
            lock (_gate)
            {
                var problems = new Dictionary<int, string>(_problems);
                foreach (var id in _gone)
                {
                    problems[id] = "The other end says this channel no longer exists (for Discord: the webhook was deleted). Enter a new target.";
                }

                return problems;
            }
        }
    }

    public IReadOnlyDictionary<string, IAlertChannelType> Types => _types;

    public void Raise(Alert alert) => _queue.Writer.TryWrite(alert);

    /// <summary>Reloads the channels; an edited channel is tried again even if it was gone (ALR-009).</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var active = new List<(AlertChannel, IAlertSender)>();
        var problems = new Dictionary<int, string>();
        foreach (var channel in await _store.ListAsync(ct))
        {
            if (!channel.Readable || channel.Target is null)
            {
                problems[channel.Id] = "Its stored target cannot be decrypted (was Mailgate:Secrets:Key changed?). Enter it again.";
                continue;
            }

            if (!_types.TryGetValue(channel.Type, out var type))
            {
                problems[channel.Id] = $"Mailgate has no channel type '{channel.Type}'.";
                continue;
            }

            if (channel.Enabled)
            {
                active.Add((channel, type.CreateSender(channel.Target)));
            }
        }

        lock (_gate)
        {
            _active = active;
            _problems = problems;
            _gone.Clear();
        }
    }

    /// <summary>Posts queued alerts until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var alert in _queue.Reader.ReadAllAsync(ct))
            {
                await HandleAsync(alert, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Posts every alert queued so far (tests).</summary>
    public async Task DrainAsync(CancellationToken ct = default)
    {
        while (_queue.Reader.TryRead(out var alert))
        {
            await HandleAsync(alert, ct);
        }
    }

    /// <summary>Posts a test straight to one channel, enabled or not, without the queue or the throttle (ALR-010).</summary>
    public async Task<AlertPostOutcome?> TestAsync(AlertChannel channel, CancellationToken ct = default)
    {
        if (!channel.Readable || channel.Target is null || !_types.TryGetValue(channel.Type, out var type))
        {
            return null;
        }

        var outcome = await type.CreateSender(channel.Target).PostAsync(
            new Alert(AlertKind.Test, "test", "Test alert from mailgate", $"This is a test of the alert channel **{channel.Name}**. Failures will be posted here."),
            null,
            ct);
        if (outcome == AlertPostOutcome.Gone)
        {
            lock (_gate)
            {
                _gone.Add(channel.Id);
            }
        }

        return outcome;
    }

    private async Task HandleAsync(Alert alert, CancellationToken ct)
    {
        IReadOnlyList<(AlertChannel Channel, IAlertSender Sender)> targets;
        lock (_gate)
        {
            targets = _active.Where(a => !_gone.Contains(a.Channel.Id)).ToList();
        }

        if (targets.Count == 0)
        {
            return;
        }

        var decision = _throttle.Consider(alert.Subject);
        if (!decision.Post)
        {
            return;
        }

        var notes = new List<string>();
        if (decision.HeldBack > 0)
        {
            notes.Add($"({decision.HeldBack} more like this in the last hour were not posted.)");
        }

        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
        {
            notes.Add($"({dropped} alerts were dropped because too many came at once.)");
        }

        var note = notes.Count == 0 ? null : string.Join("\n", notes);
        foreach (var (channel, sender) in targets)
        {
            if (await sender.PostAsync(alert, note, ct) == AlertPostOutcome.Gone)
            {
                lock (_gate)
                {
                    _gone.Add(channel.Id);
                }
            }
        }
    }
}
