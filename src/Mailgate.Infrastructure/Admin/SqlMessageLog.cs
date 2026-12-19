using Mailgate.Core.Admin;
using Mailgate.Core.Queue;
using Mailgate.Core.Suppression;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Admin;

/// <summary>
/// The message log over the Messages table. It selects only the columns the log shows (plus whether the content was erased and how many
/// recipients and files there are, never their addresses or names), so the subject, the bodies and the files never leave the database,
/// and it masks the recipient before anything leaves this class (ADM-022).
/// </summary>
public sealed class SqlMessageLog(IDbContextFactory<MailgateDbContext> factory) : IMessageLog
{
    public async Task<MessageLogPage> QueryAsync(MessageLogQuery query, int skip, int take, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var messages = ctx.Messages.AsNoTracking().AsQueryable();

        messages = MessageLogFilter.Apply(messages, query, ctx.MessageRecipients);

        var total = await messages.CountAsync(ct);
        var rows = await messages
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Skip(skip)
            .Take(take)
            .Select(m => new
            {
                m.Id,
                m.SiteId,
                To = m.Email.To,
                m.Status,
                m.Attempts,
                m.Provider,
                m.CreatedAt,
                m.SentAt,
                m.Delivery,
                m.DeliveryDetail,
                m.LastError,
                m.IsTest,
                ContentErased = m.Email.Subject == string.Empty && m.Email.HtmlBody == null && m.Email.TextBody == null,
                Recipients = ctx.MessageRecipients.Count(r => r.MessageId == m.Id),
                Files = ctx.MessageAttachments.Count(a => a.MessageId == m.Id),
            })
            .ToListAsync(ct);

        return new MessageLogPage(
            rows.Select(r => new MessageLogEntry(
                r.Id, r.SiteId, RecipientMask.Mask(r.To), r.Status, r.Attempts, r.Provider, r.CreatedAt, r.SentAt, r.Delivery, r.DeliveryDetail, r.LastError, r.IsTest, r.ContentErased, Math.Max(r.Recipients, 1), r.Files)).ToList(),
            total);
    }
}

/// <summary>The message log's filters (ADM-021, ADM-024, PRV-025), shared by the log and by sending again (QUE-032).</summary>
internal static class MessageLogFilter
{
    public static IQueryable<QueuedMessage> Apply(IQueryable<QueuedMessage> messages, MessageLogQuery query, IQueryable<RecipientRow> recipients)
    {
        if (!string.IsNullOrEmpty(query.SiteId))
        {
            messages = messages.Where(m => m.SiteId == query.SiteId);
        }

        if (query.Status is { } status)
        {
            messages = messages.Where(m => m.Status == status);
        }

        if (query.Delivery is { } delivery)
        {
            messages = messages.Where(m => m.Delivery == delivery);
        }

        if (query.CreatedFrom is { } from)
        {
            messages = messages.Where(m => m.CreatedAt >= from);
        }

        if (query.CreatedBefore is { } before)
        {
            messages = messages.Where(m => m.CreatedAt < before);
        }

        if (SuppressionAddress.Normalize(query.Recipient) is { } recipient)
        {
            // An equality test on the whole address, never LIKE: a wildcard in the text is just a character that matches nothing.
            // ADM-078: any of the message's recipients, CC and BCC included.
            messages = messages.Where(m => m.Email.To.ToLower() == recipient
                || recipients.Any(r => r.MessageId == m.Id && r.Address.ToLower() == recipient));
        }

        if (query.Tests is { } tests)
        {
            messages = messages.Where(m => m.IsTest == tests);
        }

        return messages;
    }
}
