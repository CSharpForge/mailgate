using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Core.Sites;
using Mailgate.Core.Suppression;

namespace Mailgate.Core.Submission;

public abstract record SubmissionResult
{
    public sealed record Accepted(Guid Id) : SubmissionResult;

    public sealed record Rejected(IReadOnlyDictionary<string, string> Errors) : SubmissionResult;

    public sealed record Suppressed(SuppressionReason Reason) : SubmissionResult;

    /// <summary>The site already submitted this idempotency key; this is the original message.</summary>
    public sealed record Replayed(Guid Id) : SubmissionResult;
}

/// <summary>What a site may learn about its message. Deliberately has no recipient, subject or body.</summary>
public sealed record MessageStatusView(
    Guid Id,
    MessageStatus Status,
    int Attempts,
    string? Provider,
    DateTimeOffset? SentAt,
    string? LastError,
    DeliveryState? Delivery = null,
    string? DeliveryDetail = null,
    DateTimeOffset? DeliveryUpdatedAt = null);

/// <summary>Validates a site's request and queues it, and reports the status of a site's own messages.</summary>
public sealed class EmailSubmissionService(
    IMessageEnqueuer enqueuer,
    IMessageReader reader,
    TimeProvider time,
    ISuppressionList suppression)
{
    public async Task<SubmissionResult> SubmitAsync(
        Site site,
        SendEmailRequest request,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string>(EmailRequestValidator.Validate(request));

        // API-016: there is no shared From address, so a site without its own cannot send (SIT-010).
        if (string.IsNullOrWhiteSpace(site.FromAddress))
        {
            errors["from"] = "This site has no From address. Set one on the admin interface's Sites page.";
        }

        if (idempotencyKey is not null)
        {
            if (!IdempotencyKeys.IsValid(idempotencyKey))
            {
                errors["idempotencyKey"] = $"Must be 1 to {IdempotencyKeys.MaxLength} visible ASCII characters, with no spaces.";
            }
            else if (await reader.FindByIdempotencyKeyAsync(site.Id, idempotencyKey, ct) is { } original)
            {
                // A repeat of an earlier request: answer with the original, whatever has changed since (suppression, body).
                return new SubmissionResult.Replayed(original.Id);
            }
        }

        if (errors.Count > 0)
        {
            return new SubmissionResult.Rejected(errors);
        }

        var listed = await suppression.FindAsync(request.To!, ct);
        if (listed is not null)
        {
            return new SubmissionResult.Suppressed(listed.Reason);
        }

        // The From name and From address always come from the site's configuration, never from the request (API-005, API-015).
        var email = new OutgoingEmail(
            request.To!,
            site.DisplayName,
            request.ReplyTo ?? site.ReplyTo,
            request.Subject!,
            request.HtmlBody,
            request.TextBody,
            site.FromAddress);

        var message = QueuedMessage.Create(site.Id, email, time.GetUtcNow(), idempotencyKey: idempotencyKey);
        try
        {
            await enqueuer.EnqueueAsync(message, ct);
        }
        catch (DuplicateIdempotencyKeyException) when (idempotencyKey is not null)
        {
            // Another request with the same key got in first; both callers end up with that one message.
            var winner = await reader.FindByIdempotencyKeyAsync(site.Id, idempotencyKey, ct) ?? throw new InvalidOperationException("The message that won the idempotency race could not be found.");
            return new SubmissionResult.Replayed(winner.Id);
        }

        return new SubmissionResult.Accepted(message.Id);
    }

    /// <summary>Null when the message does not exist or belongs to another site (the caller answers 404 either way).</summary>
    public async Task<MessageStatusView?> GetStatusAsync(Site site, Guid id, CancellationToken ct = default)
    {
        var message = await reader.GetAsync(id, ct);
        if (message is null || message.SiteId != site.Id)
        {
            return null;
        }

        return new MessageStatusView(
            message.Id,
            message.Status,
            message.Attempts,
            message.Provider,
            message.SentAt,
            message.LastError,
            message.Delivery,
            message.DeliveryDetail,
            message.DeliveryUpdatedAt);
    }
}
