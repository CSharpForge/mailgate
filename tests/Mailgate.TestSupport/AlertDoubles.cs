using Mailgate.Core.Alerts;

namespace Mailgate.TestSupport;

/// <summary>Keeps every alert raised, in order. Thread-safe.</summary>
public sealed class RecordingAlertSink : IAlertSink
{
    private readonly object _gate = new();
    private readonly List<Alert> _alerts = [];

    public bool Enabled => true;

    public IReadOnlyList<Alert> Alerts
    {
        get
        {
            lock (_gate)
            {
                return _alerts.ToList();
            }
        }
    }

    public void Raise(Alert alert)
    {
        lock (_gate)
        {
            _alerts.Add(alert);
        }
    }
}

/// <summary>Alert channels in memory. <see cref="Unreadable"/> makes a channel look like one whose target cannot be decrypted.</summary>
public sealed class InMemoryAlertChannelStore : IAlertChannelStore
{
    private readonly object _gate = new();
    private readonly List<AlertChannel> _channels = [];
    private int _next;

    public HashSet<int> Unreadable { get; } = [];

    public Task<IReadOnlyList<AlertChannel>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<AlertChannel>>(_channels
                .Select(c => Unreadable.Contains(c.Id) ? c with { Target = null, Readable = false } : c)
                .ToList());
        }
    }

    public Task<int?> AddAsync(AlertChannelSettings channel, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_channels.Any(c => string.Equals(c.Name, channel.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult<int?>(null);
            }

            var id = ++_next;
            _channels.Add(new AlertChannel(id, channel.Type, channel.Name, channel.Enabled, channel.Target));
            return Task.FromResult<int?>(id);
        }
    }

    public Task<bool> UpdateAsync(int id, AlertChannelSettings channel, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var index = _channels.FindIndex(c => c.Id == id);
            if (index < 0 || _channels.Any(c => c.Id != id && string.Equals(c.Name, channel.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(false);
            }

            _channels[index] = new AlertChannel(id, channel.Type, channel.Name, channel.Enabled, channel.Target);
            Unreadable.Remove(id);
            return Task.FromResult(true);
        }
    }

    public Task RemoveAsync(int id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _channels.RemoveAll(c => c.Id == id);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// A channel type for tests, named <c>discord</c> by default so pages look real. Targets must start with https://; a target containing
/// "gone" answers Gone, one containing "fail" answers Failed. Every post is recorded with its target.
/// </summary>
public sealed class FakeAlertChannelType(string type = "discord") : IAlertChannelType
{
    private readonly object _gate = new();
    private readonly List<(string Target, Alert Alert, string? Note)> _posts = [];

    public string Type { get; } = type;

    public string DisplayName => "Fake " + Type;

    public string TargetLabel => "Webhook URL";

    public string TargetHint => "Any https:// address.";

    public IReadOnlyList<(string Target, Alert Alert, string? Note)> Posts
    {
        get
        {
            lock (_gate)
            {
                return _posts.ToList();
            }
        }
    }

    public string? Validate(string target) => target.StartsWith("https://", StringComparison.Ordinal) ? null : "Must start with https://.";

    public IAlertSender CreateSender(string target) => new Sender(this, target);

    private sealed class Sender(FakeAlertChannelType type, string target) : IAlertSender
    {
        public Task<AlertPostOutcome> PostAsync(Alert alert, string? note, CancellationToken ct = default)
        {
            lock (type._gate)
            {
                type._posts.Add((target, alert, note));
            }

            return Task.FromResult(
                target.Contains("gone", StringComparison.Ordinal) ? AlertPostOutcome.Gone
                : target.Contains("fail", StringComparison.Ordinal) ? AlertPostOutcome.Failed
                : AlertPostOutcome.Posted);
        }
    }
}
