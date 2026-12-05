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
}

/// <summary>Takes one due message, sends it through the provider chosen by rotation and records the outcome.</summary>
public sealed class MessageDispatcher : IMessageDispatcher
{
    private readonly IMessageWorkQueue _queue;
    private readonly IProviderSelector _selector;
    private readonly IReadOnlyDictionary<string, IEmailProvider> _providers;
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
    {
        _queue = queue;
        _selector = selector;
        _providers = providers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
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
            var choice = await _selector.SelectAsync(ct);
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
            var provider = _providers.GetValueOrDefault(name)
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
