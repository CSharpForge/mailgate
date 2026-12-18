using Mailgate.Core.Admin;
using Mailgate.Core.Suppression;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Admin;

/// <summary>
/// The message log over the Messages table. It selects only the columns the log shows, so the subject and the bodies are never read,
/// and it masks the recipient before anything leaves this class (ADM-022).
/// </summary>
public sealed class SqlMessageLog(IDbContextFactory<MailgateDbContext> factory) : IMessageLog
{
    public async Task<MessageLogPage> QueryAsync(MessageLogQuery query, int skip, int take, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var messages = ctx.Messages.AsNoTracking().AsQueryable();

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
            messages = messages.Where(m => m.Email.To.ToLower() == recipient);
        }

        if (query.Tests is { } tests)
        {
            messages = messages.Where(m => m.IsTest == tests);
        }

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
            })
            .ToListAsync(ct);

        return new MessageLogPage(
            rows.Select(r => new MessageLogEntry(
                r.Id, r.SiteId, RecipientMask.Mask(r.To), r.Status, r.Attempts, r.Provider, r.CreatedAt, r.SentAt, r.Delivery, r.DeliveryDetail, r.LastError, r.IsTest)).ToList(),
            total);
    }
}
