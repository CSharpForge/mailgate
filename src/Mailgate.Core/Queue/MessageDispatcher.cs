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

        // The address may have been suppressed after the message was queued, so check again right before sending.
        var suppressed = await _suppression.FindAsync(message.Email.To, ct);
        if (suppressed is not null)
        {
            await _queue.MarkSuppressedAsync(message.Id, $"Recipient is suppressed ({suppressed.Reason}).", _time.GetUtcNow(), ct);
            return DispatchResult.Suppressed;
        }

        // Each quota error removes one provider from rotation, so this loop ends.
        while (true)
        {
            var choice = await _selector.SelectForAsync(message.Email.FromAddress, ct);
            if (choice.Provider is null && choice.NextAvailableAt is null)
            {
                // Nothing is set up: not a failure and not an attempt, so the message can wait as long as it takes (PRV-003).
                await _queue.RescheduleAsync(message.Id, _time.GetUtcNow() + NoProviderDelay, message.Attempts, NoProviderNote, ct);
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
                return DispatchResult.WaitingForQuota;
            }

            var name = choice.Provider.Name;
            var provider = _providers.Find(name)
                ?? throw new InvalidOperationException($"No adapter is registered for provider '{name}'.");

            var result = await SendAsync(provider, message, ct);
            switch (result.Outcome)
            {
                case SendOutcome.Sent:
                    await _selector.RecordSentAsync(name, ct);
                    await _queue.MarkSentAsync(message.Id, name, _time.GetUtcNow(), result.ProviderMessageId, ct);
                    return DispatchResult.Sent;

                case SendOutcome.QuotaExceeded:
                    await _selector.ReportQuotaExceededAsync(name, ct);
                    continue;

                case SendOutcome.TransientFailure:
                    return await RetryOrFailAsync(message, result.Detail, ct);

                default:
                    await _queue.MarkFailedAsync(message.Id, message.Attempts + 1, result.Detail ?? "Rejected by the provider.", _time.GetUtcNow(), ct);
                    return DispatchResult.Failed;
            }
        }
    }

    private static async Task<SendResult> SendAsync(IEmailProvider provider, QueuedMessage message, CancellationToken ct)
    {
        try
        {
            return await provider.SendAsync(message.Email, ct);
        }
        // A timeout is also an OperationCanceledException; only a cancellation the caller asked for (shutdown) propagates.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Type and message only: the exception must never carry the email body or recipient.
            return SendResult.TransientFailure($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<DispatchResult> RetryOrFailAsync(QueuedMessage message, string? detail, CancellationToken ct)
    {
        var attempts = message.Attempts + 1;
        var error = detail ?? "Temporary failure.";

        if (_retry.IsExhausted(attempts))
        {
            await _queue.MarkFailedAsync(message.Id, attempts, error, _time.GetUtcNow(), ct);
            return DispatchResult.Failed;
        }

        var next = _time.GetUtcNow() + _retry.DelayAfter(attempts);
        await _queue.RescheduleAsync(message.Id, next, attempts, error, ct);
        return DispatchResult.Retrying;
    }
}
