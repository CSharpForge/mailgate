namespace Mailgate.Core.Alerts;

public enum AlertKind
{
    MessageFailed,
    AccountProblem,
    NoProvider,
    QuotaWaiting,
    QuotaExhausted,
    ProviderLeftOut,
    Test,

    /// <summary>The domain health check found a new problem (domains.md DOM-024, ALR-015).</summary>
    DomainProblem,
}

/// <summary>
/// A notice for the owner (docs/specs/alerts.md). <see cref="Subject"/> groups repeats for throttling (ALR-006). The text holds no
/// recipient, subject, body or key (ALR-008).
/// </summary>
public sealed record Alert(AlertKind Kind, string Subject, string Title, string Description);

/// <summary>Where alerts go. <see cref="Raise"/> never blocks and never throws (ALR-007).</summary>
public interface IAlertSink
{
    bool Enabled { get; }

    void Raise(Alert alert);
}

/// <summary>No alerts: used when no Discord webhook is configured (ALR-001).</summary>
public sealed class NullAlertSink : IAlertSink
{
    public static NullAlertSink Instance { get; } = new();

    public bool Enabled => false;

    public void Raise(Alert alert)
    {
    }
}

/// <summary>Whether to post an alert now, and how many of its subject were held back since the last post.</summary>
public readonly record struct AlertDecision(bool Post, int HeldBack);

/// <summary>Posts each subject at most once per window and counts the repeats in between (ALR-006). Thread-safe.</summary>
public sealed class AlertThrottle(TimeProvider time, TimeSpan window)
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(1);

    private readonly Dictionary<string, (DateTimeOffset Posted, int HeldBack)> _subjects = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public AlertDecision Consider(string subject)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_subjects.TryGetValue(subject, out var last) && now - last.Posted < window)
            {
                _subjects[subject] = (last.Posted, last.HeldBack + 1);
                return new AlertDecision(false, 0);
            }

            var heldBack = last.HeldBack;
            _subjects[subject] = (now, 0);
            return new AlertDecision(true, heldBack);
        }
    }
}
