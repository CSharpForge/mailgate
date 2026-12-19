using Mailgate.Core.Alerts;
using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;
using Mailgate.Core.Suppression;

namespace Mailgate.Core.Queue;

public enum DispatchResult
{
    /// <summary>No message was due.</summary>
    Idle,

    Sent,

    /// <summary>A temporary failure; the message was rescheduled.</summary>
    Retrying,

    /// <summary>The message failed for good.</summary>
    Failed,

    /// <summary>Every provider is used up; the message waits for the next quota reset.</summary>
    WaitingForQuota,

    /// <summary>The recipient is suppressed; nothing was sent.</summary>
    Suppressed,

    /// <summary>No provider is set up yet; the message waits a minute and is tried again (PRV-003).</summary>
    WaitingForProvider,
}

/// <summary>Takes one due message, sends it through the provider chosen by rotation and records the outcome.</summary>
public sealed class MessageDispatcher : IMessageDispatcher
{
    private readonly IMessageWorkQueue _queue;
    private readonly IProviderSelector _selector;
    /// <summary>How long a message waits before it is tried again while no provider is set up (PRV-003).</summary>
    public static readonly TimeSpan NoProviderDelay = TimeSpan.FromMinutes(1);

    public const string NoProviderNote = "Waiting for a provider to be set up in the admin interface.";

    private readonly IEmailProviderSource _providers;
    private readonly RetryPolicy _retry;
    private readonly TimeProvider _time;
    private readonly ISuppressionList _suppression;
    private IAlertSink _alerts = NullAlertSink.Instance;

    /// <summary>Where failures are reported (alerts.md); none by default.</summary>
    public IAlertSink Alerts
    {
        get => _alerts;
        init => _alerts = value ?? NullAlertSink.Instance;
    }

    public MessageDispatcher(
        IMessageWorkQueue queue,
        IProviderSelector selector,
        IEnumerable<IEmailProvider> providers,
        RetryPolicy retry,
        TimeProvider time,
        ISuppressionList suppression)
        : this(queue, selector, new FixedEmailProviderSource(providers), retry, time, suppression)
    {
    }

    public MessageDispatcher(
        IMessageWorkQueue queue,
        IProviderSelector selector,
        IEmailProviderSource providers,
        RetryPolicy retry,
        TimeProvider time,
        ISuppressionList suppression)
    {
        _queue = queue;
        _selector = selector;
        _providers = providers;
        _retry = retry;
        _time = time;
        _suppression = suppression;
    }

    public async Task<DispatchResult> ProcessNextAsync(CancellationToken ct = default)
    {
        var message = await _queue.ClaimNextAsync(_time.GetUtcNow(), ct);
        if (message is null)
        {
            return DispatchResult.Idle;
        }

        // An address may have been suppressed after the message was queued, so check each again right before sending (SUP-006, SUP-008).
        var recipients = message.Recipients.Count > 0 ? message.Recipients : [new MessageRecipient(0, message.Email.To, RecipientKind.To)];
        var newlySuppressed = new List<int>();
        Suppression.SuppressionEntry? firstSuppressed = null;
        foreach (var recipient in recipients.Where(r => !r.Suppressed))
        {
            var listed = await _suppression.FindAsync(recipient.Address, ct);
            if (listed is not null)
            {
                recipient.MarkSuppressed();
                newlySuppressed.Add(recipient.Position);
                firstSuppressed ??= listed;
            }
        }

        if (newlySuppressed.Count > 0)
        {
            await _queue.MarkRecipientsSuppressedAsync(message.Id, newlySuppressed, ct);
        }

        var email = message.Recipients.Count > 0 ? message.SendableEmail() : (newlySuppressed.Count > 0 ? null : message.Email);
        if (email is null)
        {
            var reason = firstSuppressed?.Reason.ToString() ?? "every To address";
            await _queue.MarkSuppressedAsync(message.Id, $"Recipient is suppressed ({reason}).", _time.GetUtcNow(), ct);
            return DispatchResult.Suppressed;
        }

        var count = email.AllRecipients.Count;

        // Each quota error removes one provider from rotation, so this loop ends.
        while (true)
        {
            var choice = await _selector.SelectForAsync(email.FromAddress, count, ct);
            if (choice.Provider is null && choice.NextAvailableAt is null)
            {
                // Nothing is set up: not a failure and not an attempt, so the message can wait as long as it takes (PRV-003).
                await _queue.RescheduleAsync(message.Id, _time.GetUtcNow() + NoProviderDelay, message.Attempts, NoProviderNote, ct);
                var domain = DomainOf(message);
                _alerts.Raise(new Alert(
                    AlertKind.NoProvider,
                    "no-provider:" + domain,
                    "Mail is waiting: no provider may send for " + domain,
                    $"Mail from site **{message.SiteId}** waits because no provider may send for **{domain}**" +
                    (count > 1 ? $" with {count} recipients (a provider whose quota is smaller can never take it)" : "") +
                    ". Add a provider, or verify the domain on the Domains page."));
                return DispatchResult.WaitingForProvider;
            }

            if (choice.Provider is null)
            {
                await _queue.RescheduleAsync(
                    message.Id,
                    choice.NextAvailableAt!.Value,
                    message.Attempts,
                    "Waiting for provider quota to reset.",
                    ct);
                var waiting = DomainOf(message);
                _alerts.Raise(new Alert(
                    AlertKind.QuotaWaiting,
                    "quota-wait:" + waiting,
                    "Mail is waiting: every provider for " + waiting + " is out of quota",
                    $"Mail from site **{message.SiteId}** waits until {choice.NextAvailableAt!.Value.UtcDateTime:yyyy-MM-dd HH:mm} UTC, when the first provider's free quota resets."));
                return DispatchResult.WaitingForQuota;
            }

            var name = choice.Provider.Name;
            var provider = _providers.Find(name)
                ?? throw new InvalidOperationException($"No adapter is registered for provider '{name}'.");

            var result = await SendAsync(provider, email, ct);
            switch (result.Outcome)
            {
                case SendOutcome.Sent:
                    // ROT-017: every recipient sent to counts against the quota.
                    await _selector.RecordSentAsync(name, count, ct);
                    await _queue.MarkSentAsync(message.Id, name, _time.GetUtcNow(), result.ProviderMessageId, result.RecipientIds, ct);
                    return DispatchResult.Sent;

                case SendOutcome.QuotaExceeded:
                    await _selector.ReportQuotaExceededAsync(name, ct);
                    _alerts.Raise(new Alert(
                        AlertKind.QuotaExhausted,
                        "quota:" + name,
                        name + " is out of its free quota",
                        $"**{name}** reported that its free quota is used up. Mailgate skips it until its window resets and uses the next provider."));
                    continue;

                case SendOutcome.TransientFailure:
                    if (result.NeedsOwner)
                    {
                        _alerts.Raise(new Alert(
                            AlertKind.AccountProblem,
                            "account:" + name,
                            name + " refused its key or account",
                            $"**{name}** answered: {result.Detail}\nCheck the key on the Providers page and the account at {name}. Mail is retried meanwhile."));
                    }

                    return await RetryOrFailAsync(message, name, result.Detail, ct);

                default:
                    await _queue.MarkFailedAsync(message.Id, message.Attempts + 1, result.Detail ?? "Rejected by the provider.", _time.GetUtcNow(), ct);
                    RaiseFailed(message, name, result.Detail ?? "Rejected by the provider.");
                    return DispatchResult.Failed;
            }
        }
    }

    private static async Task<SendResult> SendAsync(IEmailProvider provider, OutgoingEmail email, CancellationToken ct)
    {
        try
        {
            return await provider.SendAsync(email, ct);
        }
        // A timeout is also an OperationCanceledException; only a cancellation the caller asked for (shutdown) propagates.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Type and message only: the exception must never carry the email body or recipient.
            return SendResult.TransientFailure($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>ALR-002: a message failed for good. The text names the site, provider and recorded reason only.</summary>
    private void RaiseFailed(QueuedMessage message, string provider, string reason) =>
        _alerts.Raise(new Alert(
            AlertKind.MessageFailed,
            $"failed:{message.SiteId}:{provider}",
            $"Mail failed for {message.SiteId}",
            $"A message from site **{message.SiteId}** failed for good through **{provider}**: {reason}\nSee the Messages page in the mailgate admin."));

    private static string DomainOf(QueuedMessage message) => SendingDomains.DomainOf(message.Email.FromAddress) ?? "(no From address)";

    private async Task<DispatchResult> RetryOrFailAsync(QueuedMessage message, string provider, string? detail, CancellationToken ct)
    {
        var attempts = message.Attempts + 1;
        var error = detail ?? "Temporary failure.";

        if (_retry.IsExhausted(attempts))
        {
            await _queue.MarkFailedAsync(message.Id, attempts, error, _time.GetUtcNow(), ct);
            RaiseFailed(message, provider, error);
            return DispatchResult.Failed;
        }

        var next = _time.GetUtcNow() + _retry.DelayAfter(attempts);
        await _queue.RescheduleAsync(message.Id, next, attempts, error, ct);
        return DispatchResult.Retrying;
    }
}
