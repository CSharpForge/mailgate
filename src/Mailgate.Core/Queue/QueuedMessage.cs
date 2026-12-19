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

    private List<MessageRecipient> _recipients = [];

    public Guid Id { get; private set; }

    /// <summary>Every recipient in request order, the first To address first (QUE-033). Empty only for a message the store did not load them for.</summary>
    public IReadOnlyList<MessageRecipient> Recipients => _recipients;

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
            _recipients = email.AllRecipients.Select((r, i) => new MessageRecipient(i, r.Address, r.Kind)).ToList(),
        };
    }

    /// <summary>For the store: the recipients and files it keeps apart from the message row (QUE-033).</summary>
    public void Restore(IEnumerable<MessageRecipient> recipients, IReadOnlyList<EmailAttachment>? attachments)
    {
        _recipients = recipients.OrderBy(r => r.Position).ToList();
        if (_recipients.Count > 0)
        {
            Email = Email with
            {
                To = _recipients[0].Address,
                Others = _recipients.Count > 1 ? _recipients.Skip(1).Select(r => new Recipient(r.Address, r.Kind)).ToList() : null,
            };
        }

        if (attachments is not null)
        {
            Email = Email with { Attachments = attachments.Count > 0 ? attachments : null };
        }
    }

    /// <summary>
    /// What to hand a provider (SUP-008): the message without its suppressed recipients, the first To left as <see cref="OutgoingEmail.To"/>.
    /// Null when no To address is left.
    /// </summary>
    public OutgoingEmail? SendableEmail()
    {
        var left = (_recipients.Count > 0 ? _recipients : [new MessageRecipient(0, Email.To, RecipientKind.To)])
            .Where(r => !r.Suppressed).OrderBy(r => r.Position).ToList();
        var first = left.FirstOrDefault(r => r.Kind == RecipientKind.To);
        if (first is null)
        {
            return null;
        }

        var others = left.Where(r => r != first).Select(r => new Recipient(r.Address, r.Kind)).ToList();
        return Email with { To = first.Address, Others = others.Count > 0 ? others : null };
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
        => MarkSent(provider, at, providerMessageId, null);

    /// <summary>
    /// Sent; every recipient that was sent to gets the id the provider gave for its address (DLV-009), else the message's id.
    /// </summary>
    public void MarkSent(string provider, DateTimeOffset at, string? providerMessageId, IReadOnlyDictionary<string, string>? recipientIds)
    {
        Status = MessageStatus.Sent;
        Provider = provider;
        SentAt = at;
        FinishedAt = at;
        LastError = null;
        ProviderMessageId = ProviderMessageIds.Normalize(providerMessageId);
        foreach (var recipient in _recipients.Where(r => !r.Suppressed))
        {
            recipient.SetProviderMessageId(recipientIds?.GetValueOrDefault(recipient.Address.ToLowerInvariant()) ?? providerMessageId);
        }
    }

    /// <summary>
    /// A report for this message (DLV-009): among the recipients sent to that <paramref name="providerMessageId"/> belongs to (all of them
    /// when it is the message's own id), applied to those with <paramref name="email"/>, or to all of them when it names none; then to the
    /// message itself (DLV-003). Returns whether anything changed.
    /// </summary>
    public bool ApplyDelivery(DeliveryState state, string? detail, DateTimeOffset at, string? email, string? providerMessageId)
    {
        var id = ProviderMessageIds.Normalize(providerMessageId);
        var sent = _recipients.Where(r => !r.Suppressed).ToList();
        if (sent.Where(r => id is not null && r.ProviderMessageId == id).ToList() is { Count: > 0 } covered)
        {
            sent = covered;
        }

        var named = string.IsNullOrWhiteSpace(email) ? [] : sent.Where(r => string.Equals(r.Address, email.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var changed = false;
        foreach (var recipient in named.Count > 0 ? named : sent)
        {
            changed |= recipient.ApplyDelivery(state, detail, at);
        }

        return ApplyDelivery(state, detail, at) | changed;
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

    /// <summary>Blanks the subject and both bodies and drops the files (QUE-034), keeping the recipients and everything else. False when there was nothing left to blank.</summary>
    public bool EraseContent()
    {
        if (ContentErased)
        {
            return false;
        }

        Email = Email with { Subject = string.Empty, HtmlBody = null, TextBody = null, Attachments = null };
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
