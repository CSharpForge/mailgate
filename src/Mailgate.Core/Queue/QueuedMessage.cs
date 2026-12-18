using Mailgate.Core.Delivery;

namespace Mailgate.Core.Queue;

/// <summary>A message waiting for, being sent by, or finished with a provider.</summary>
public sealed class QueuedMessage
{
    // Parameterless constructor is for the persistence layer to materialise rows.
    private QueuedMessage()
    {
        SiteId = string.Empty;
        Email = new OutgoingEmail(string.Empty, string.Empty, null, string.Empty, null, null);
    }

    public Guid Id { get; private set; }

    public string SiteId { get; private set; }

    public OutgoingEmail Email { get; private set; }

    public MessageStatus Status { get; private set; }

    /// <summary>Failed send attempts so far. Waiting for quota does not count.</summary>
    public int Attempts { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    public string? Provider { get; private set; }

    public DateTimeOffset? SentAt { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>The id the provider gave when it accepted the message, normalised.</summary>
    public string? ProviderMessageId { get; private set; }

    /// <summary>What the provider reported afterwards (null until it reports something).</summary>
    public DeliveryState? Delivery { get; private set; }

    public string? DeliveryDetail { get; private set; }

    public DateTimeOffset? DeliveryUpdatedAt { get; private set; }

    /// <summary>When the message reached a final state (Sent, Failed or Suppressed); null while it is Queued or Sending. Retention counts from here.</summary>
    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>Chosen by the site; a site's key is unique, so a repeated request finds the original message.</summary>
    public string? IdempotencyKey { get; private set; }

    /// <summary>A test the owner sent through one provider from the admin interface (provider-setup.md PRV-025); stored finished.</summary>
    public bool IsTest { get; private set; }

    public static QueuedMessage Create(
        string siteId,
        OutgoingEmail email,
        DateTimeOffset now,
        DateTimeOffset? dueAt = null,
        string? idempotencyKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siteId);
        ArgumentNullException.ThrowIfNull(email);

        return new QueuedMessage
        {
            Id = Guid.NewGuid(),
            SiteId = siteId,
            Email = email,
            Status = MessageStatus.Queued,
            CreatedAt = now,
            NextAttemptAt = dueAt ?? now,
            IdempotencyKey = idempotencyKey,
        };
    }

    /// <summary>
    /// A test that was already handed to <paramref name="provider"/> (PRV-025): Sent with the provider's message id when it accepted it,
    /// otherwise Failed after one attempt with the provider's answer. Either way it is finished and the worker never takes it.
    /// </summary>
    public static QueuedMessage CreateTest(string siteId, OutgoingEmail email, string provider, SendResult result, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(result);

        var message = Create(siteId, email, at);
        message.IsTest = true;
        if (result.Outcome == SendOutcome.Sent)
        {
            message.MarkSent(provider, at, result.ProviderMessageId);
        }
        else
        {
            message.MarkFailed(1, result.Detail ?? "Refused by the provider.", at);
            message.Provider = provider;
        }

        return message;
    }

    public void MarkSending() => Status = MessageStatus.Sending;

    public void MarkSent(string provider, DateTimeOffset at, string? providerMessageId = null)
    {
        Status = MessageStatus.Sent;
        Provider = provider;
        SentAt = at;
        FinishedAt = at;
        LastError = null;
        ProviderMessageId = ProviderMessageIds.Normalize(providerMessageId);
    }

    /// <summary>Records a provider's delivery report unless it would lower the current state. Returns whether it was applied.</summary>
    public bool ApplyDelivery(DeliveryState state, string? detail, DateTimeOffset at)
    {
        if (!DeliveryStates.Supersedes(state, Delivery))
        {
            return false;
        }

        Delivery = state;
        DeliveryDetail = detail is { Length: > MaxDeliveryDetail } ? detail[..MaxDeliveryDetail] : detail;
        DeliveryUpdatedAt = at;
        return true;
    }

    public const int MaxDeliveryDetail = 500;

    /// <summary>The subject and both bodies were blanked by retention (ADM-060).</summary>
    public bool ContentErased => Email.Subject.Length == 0 && Email.HtmlBody is null && Email.TextBody is null;

    public const string RequeuedNote = "Sent again by the owner.";

    /// <summary>A Failed message, not a test, whose content is still stored (QUE-031).</summary>
    public bool CanRequeue => Status == MessageStatus.Failed && !IsTest && !ContentErased;

    /// <summary>Puts a message <see cref="CanRequeue"/> allows back into the queue, due at <paramref name="now"/> (QUE-031). False, changing nothing, otherwise.</summary>
    public bool Requeue(DateTimeOffset now)
    {
        if (!CanRequeue)
        {
            return false;
        }

        Status = MessageStatus.Queued;
        Attempts = 0;
        NextAttemptAt = now;
        FinishedAt = null;
        Provider = null;
        LastError = RequeuedNote;
        return true;
    }

    /// <summary>Blanks the subject and both bodies, keeping the recipient and everything else. False when there was nothing left to blank.</summary>
    public bool EraseContent()
    {
        if (ContentErased)
        {
            return false;
        }

        Email = Email with { Subject = string.Empty, HtmlBody = null, TextBody = null };
        return true;
    }

    /// <summary>Sent, Failed or Suppressed: nothing more will happen to the message except provider delivery reports.</summary>
    public bool IsFinished => Status is MessageStatus.Sent or MessageStatus.Failed or MessageStatus.Suppressed;

    public void Reschedule(DateTimeOffset nextAttemptAt, int attempts, string? error)
    {
        Status = MessageStatus.Queued;
        NextAttemptAt = nextAttemptAt;
        Attempts = attempts;
        LastError = error;
    }

    public void MarkSuppressed(string detail, DateTimeOffset at)
    {
        Status = MessageStatus.Suppressed;
        FinishedAt = at;
        LastError = detail;
    }

    public void MarkFailed(int attempts, string error, DateTimeOffset at)
    {
        Status = MessageStatus.Failed;
        FinishedAt = at;
        Attempts = attempts;
        LastError = error;
    }
}
