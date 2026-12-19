using System.Linq.Expressions;
using Mailgate.Core.Admin;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Admin;

/// <summary>
/// Puts failed messages back into the queue (QUE-031, QUE-032). Each change is one UPDATE that re-checks the conditions, so a message that
/// another request put back, or that retention erased, in the meantime is left alone.
/// </summary>
public sealed class SqlMessageRequeue(IDbContextFactory<MailgateDbContext> factory) : IMessageRequeue
{
    // The SQL form of QueuedMessage.CanRequeue.
    private static readonly Expression<Func<QueuedMessage, bool>> MayGoBack = m =>
        m.Status == MessageStatus.Failed
        && !m.IsTest
        && (m.Email.Subject != string.Empty || m.Email.HtmlBody != null || m.Email.TextBody != null);

    public async Task<bool> RequeueAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        return await PutBackAsync(ctx.Messages.Where(m => m.Id == id).Where(MayGoBack), now, ct) == 1;
    }

    public async Task<int> RequeueFailedAsync(MessageLogQuery query, int max, DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        await using var ctx = factory.CreateDbContext();
        var ids = await MessageLogFilter.Apply(ctx.Messages.AsNoTracking(), query, ctx.MessageRecipients)
            .Where(MayGoBack)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Select(m => m.Id)
            .Take(max)
            .ToListAsync(ct);
        if (ids.Count == 0)
        {
            return 0;
        }

        return await PutBackAsync(ctx.Messages.Where(m => ids.Contains(m.Id)).Where(MayGoBack), now, ct);
    }

    private static Task<int> PutBackAsync(IQueryable<QueuedMessage> messages, DateTimeOffset now, CancellationToken ct) =>
        messages.ExecuteUpdateAsync(
            set => set
                .SetProperty(m => m.Status, MessageStatus.Queued)
                .SetProperty(m => m.Attempts, 0)
                .SetProperty(m => m.NextAttemptAt, now)
                .SetProperty(m => m.FinishedAt, (DateTimeOffset?)null)
                .SetProperty(m => m.Provider, (string?)null)
                .SetProperty(m => m.LastError, QueuedMessage.RequeuedNote),
            ct);
}
