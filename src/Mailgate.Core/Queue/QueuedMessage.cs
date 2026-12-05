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

    public static QueuedMessage Create(string siteId, OutgoingEmail email, DateTimeOffset now, DateTimeOffset? dueAt = null)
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
        };
    }

    public void MarkSending() => Status = MessageStatus.Sending;

    public void MarkSent(string provider, DateTimeOffset at)
    {
        Status = MessageStatus.Sent;
        Provider = provider;
        SentAt = at;
        LastError = null;
    }

    public void Reschedule(DateTimeOffset nextAttemptAt, int attempts, string? error)
    {
        Status = MessageStatus.Queued;
        NextAttemptAt = nextAttemptAt;
        Attempts = attempts;
        LastError = error;
    }

    public void MarkFailed(int attempts, string error)
    {
        Status = MessageStatus.Failed;
        Attempts = attempts;
        LastError = error;
    }
}
