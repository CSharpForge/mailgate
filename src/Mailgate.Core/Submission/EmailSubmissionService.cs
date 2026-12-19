using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Core.Sites;
using Mailgate.Core.Suppression;
using Mailgate.Core.Templates;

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
    DateTimeOffset? DeliveryUpdatedAt = null,
    IReadOnlyList<RecipientStatusView>? Recipients = null);

/// <summary>One recipient's state, in request order (API-021). Deliberately has no address.</summary>
public sealed record RecipientStatusView(
    RecipientKind Kind,
    bool Suppressed,
    DeliveryState? Delivery,
    string? DeliveryDetail,
    DateTimeOffset? DeliveryUpdatedAt);

/// <summary>Validates a site's request and queues it, and reports the status of a site's own messages.</summary>
public sealed class EmailSubmissionService(
    IMessageEnqueuer enqueuer,
    IMessageReader reader,
    TimeProvider time,
    ISuppressionList suppression,
    ITemplateStore? templates = null)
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

        var subject = request.Subject;
        var htmlBody = request.HtmlBody;
        var textBody = request.TextBody;
        if (request.Template is not null && errors.Count == 0)
        {
            // TPL-005 to TPL-007: rendered now, so later changes to the template never touch queued mail.
            var template = templates is null ? null : await templates.FindAsync(site.Id, request.Template, ct);
            if (template is null)
            {
                errors["template"] = $"No template named {request.Template} for this site. Create it on the admin Templates page.";
            }
            else
            {
                var values = EmailRequestValidator.ReadValues(request.Values, out _)!;
                var missing = TemplateRenderer.Missing(TemplateAdmin.Placeholders(template), values);
                if (missing.Count > 0)
                {
                    errors["values"] = $"The template needs a value for: {string.Join(", ", missing)}.";
                }
                else
                {
                    subject = TemplateRenderer.Render(template.Subject, values, html: false);
                    htmlBody = template.HtmlBody is null ? null : TemplateRenderer.Render(template.HtmlBody, values, html: true);
                    textBody = template.TextBody is null ? null : TemplateRenderer.Render(template.TextBody, values, html: false);
                    var rendered = new Dictionary<string, string>();
                    EmailRequestValidator.CheckSubjectAndBodies(subject, htmlBody, textBody, rendered, "values", "values");
                    if (rendered.TryGetValue("values", out var problem))
                    {
                        errors["values"] = "With these values " + char.ToLowerInvariant(problem[0]) + problem[1..];
                    }
                }
            }
        }

        if (errors.Count > 0)
        {
            return new SubmissionResult.Rejected(errors);
        }

        // API-020, SUP-008: each address is checked; suppressed ones stay in the message, marked, and are never sent to.
        var recipients = EmailRequestValidator.Recipients(request).Select(r => r with { Address = r.Address.Trim() }).ToList();
        var suppressed = new List<int>();
        Suppression.SuppressionReason? firstReason = null;
        for (var i = 0; i < recipients.Count; i++)
        {
            var listed = await suppression.FindAsync(recipients[i].Address, ct);
            if (listed is not null)
            {
                suppressed.Add(i);
                firstReason ??= listed.Reason;
            }
        }

        if (!recipients.Where((r, i) => r.Kind == RecipientKind.To && !suppressed.Contains(i)).Any())
        {
            return new SubmissionResult.Suppressed(firstReason!.Value);
        }

        // The From name and From address always come from the site's configuration, never from the request (API-005, API-015).
        var email = new OutgoingEmail(
            recipients[0].Address,
            site.DisplayName,
            request.ReplyTo ?? site.ReplyTo,
            subject!,
            htmlBody,
            textBody,
            site.FromAddress,
            recipients.Count > 1 ? recipients.Skip(1).ToList() : null,
            request.Attachments is { Count: > 0 } ? EmailRequestValidator.Attachments(request) : null);

        var message = QueuedMessage.Create(site.Id, email, time.GetUtcNow(), idempotencyKey: idempotencyKey);
        foreach (var position in suppressed)
        {
            message.Recipients[position].MarkSuppressed();
        }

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
            message.DeliveryUpdatedAt,
            message.Recipients.OrderBy(r => r.Position)
                .Select(r => new RecipientStatusView(r.Kind, r.Suppressed, r.Delivery, r.DeliveryDetail, r.DeliveryUpdatedAt))
                .ToList());
    }
}
