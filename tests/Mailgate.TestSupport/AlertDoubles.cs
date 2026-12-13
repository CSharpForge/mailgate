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
