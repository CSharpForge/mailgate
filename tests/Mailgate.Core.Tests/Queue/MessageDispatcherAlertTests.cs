using Mailgate.Core.Alerts;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;

namespace Mailgate.Core.Tests.Queue;

/// <summary>ALR-002 to ALR-004, ALR-007, ALR-008: what the dispatcher reports, and that it never carries message content.</summary>
public class MessageDispatcherAlertTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
    private static readonly RetryPolicy Retry = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30), maxAttempts: 2);

    private readonly FakeTime _time = new(Start);
    private readonly InMemoryWorkQueue _queue = new();
    private readonly InMemoryUsageStore _usage = new();
    private readonly RecordingAlertSink _alerts = new();

    private MessageDispatcher Create(IReadOnlyList<ProviderDefinition> rotation, params IEmailProvider[] adapters) =>
        new(_queue, new ProviderSelector(rotation, _usage, _time), adapters, Retry, _time, new InMemorySuppressionList()) { Alerts = _alerts };

    private static ProviderDefinition Daily(string name, int limit = 10) => new(name, new QuotaPolicy(limit, QuotaWindow.Daily));

    private QueuedMessage Enqueue()
    {
        var message = QueuedMessage.Create(
            "site-a",
            new OutgoingEmail("secret-recipient@example.test", "Site A", "reply-secret@example.test", "Secret subject", "<p>Secret body</p>", "Secret body", "support@site-a.test"),
            _time.GetUtcNow());
        _queue.Messages.Add(message);
        return message;
    }

    private void NoContentIn(Alert alert)
    {
        foreach (var text in new[] { alert.Title, alert.Description })
        {
            Assert.DoesNotContain("secret-recipient", text);
            Assert.DoesNotContain("reply-secret", text);
            Assert.DoesNotContain("Secret subject", text);
            Assert.DoesNotContain("Secret body", text);
        }
    }

    [Fact]
    public async Task A_permanent_failure_raises_one_alert_naming_the_site_provider_and_reason()
    {
        Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.PermanentFailure("Brevo rejected the message (invalid_parameter)."));

        var result = await Create([Daily("brevo")], brevo).ProcessNextAsync();

        Assert.Equal(DispatchResult.Failed, result);
        var alert = Assert.Single(_alerts.Alerts);
        Assert.Equal((AlertKind.MessageFailed, "failed:site-a:brevo"), (alert.Kind, alert.Subject));
        Assert.Contains("site-a", alert.Description);
        Assert.Contains("invalid_parameter", alert.Description);
        Assert.Contains("Messages page", alert.Description);
        NoContentIn(alert);
    }

    [Fact]
    public async Task A_message_whose_last_retry_fails_raises_a_failure_alert_and_earlier_retries_do_not()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.TransientFailure("Brevo answered HTTP 503."), SendResult.TransientFailure("Brevo answered HTTP 503."));
        var dispatcher = Create([Daily("brevo")], brevo);

        await dispatcher.ProcessNextAsync();
        Assert.Empty(_alerts.Alerts);
        _time.Set(message.NextAttemptAt);
        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Failed, result);
        Assert.Equal(AlertKind.MessageFailed, Assert.Single(_alerts.Alerts).Kind);
    }

    [Fact]
    public async Task A_refused_key_or_account_raises_an_account_alert_and_the_message_is_retried()
    {
        Enqueue();
        var refused = SendResult.TransientFailure("Brevo rejected the API key or account (unauthorized).") with { NeedsOwner = true };
        var brevo = new ScriptedProvider("brevo", refused);

        var result = await Create([Daily("brevo")], brevo).ProcessNextAsync();

        Assert.Equal(DispatchResult.Retrying, result);
        var alert = Assert.Single(_alerts.Alerts);
        Assert.Equal((AlertKind.AccountProblem, "account:brevo"), (alert.Kind, alert.Subject));
        Assert.Contains("unauthorized", alert.Description);
        NoContentIn(alert);
    }

    [Fact]
    public async Task A_provider_out_of_quota_raises_an_alert_and_the_message_goes_to_the_next_one()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.QuotaExceeded());
        var mailjet = new ScriptedProvider("mailjet");

        await Create([Daily("brevo"), Daily("mailjet")], brevo, mailjet).ProcessNextAsync();

        Assert.Equal("mailjet", message.Provider);
        var alert = Assert.Single(_alerts.Alerts);
        Assert.Equal((AlertKind.QuotaExhausted, "quota:brevo"), (alert.Kind, alert.Subject));
    }

    [Fact]
    public async Task Mail_waiting_for_quota_or_for_any_provider_raises_an_alert_naming_the_site_and_domain()
    {
        Enqueue();
        Enqueue();
        await _usage.IncrementAsync("brevo", new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero));

        await Create([Daily("brevo", limit: 1)]).ProcessNextAsync();
        await Create([]).ProcessNextAsync();

        Assert.Equal(
            [(AlertKind.QuotaWaiting, "quota-wait:site-a.test"), (AlertKind.NoProvider, "no-provider:site-a.test")],
            _alerts.Alerts.Select(a => (a.Kind, a.Subject)));
        Assert.Contains("2026-12-14 00:00 UTC", _alerts.Alerts[0].Description);
        Assert.Contains("site-a.test", _alerts.Alerts[1].Title);
        Assert.All(_alerts.Alerts, NoContentIn);
    }

    [Fact]
    public async Task A_successful_send_raises_nothing_and_without_a_sink_nothing_breaks()
    {
        Enqueue();
        await Create([Daily("brevo")], new ScriptedProvider("brevo")).ProcessNextAsync();
        Assert.Empty(_alerts.Alerts);

        Enqueue();
        var plain = new MessageDispatcher(_queue, new ProviderSelector([Daily("brevo")], _usage, _time), [new ScriptedProvider("brevo", SendResult.PermanentFailure("no"))], Retry, _time, new InMemorySuppressionList());
        Assert.Equal(DispatchResult.Failed, await plain.ProcessNextAsync());
        Assert.IsType<NullAlertSink>(plain.Alerts);
    }
}
