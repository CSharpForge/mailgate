using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Queue;

/// <summary>
/// Clean-up of old messages in SQL Server. Both statements only look at messages in a final state with a recorded finish time, so
/// Queued and Sending messages (and anything without a finish time) are never changed or deleted.
/// </summary>
public sealed class SqlMessageRetention(IDbContextFactory<MailgateDbContext> factory) : IMessageRetention
{
    public async Task<int> EraseContentAsync(DateTimeOffset finishedAtOrBefore, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var sent = nameof(MessageStatus.Sent);
        var failed = nameof(MessageStatus.Failed);
        var suppressed = nameof(MessageStatus.Suppressed);
        // QUE-034: the files go with the content.
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE a FROM MessageAttachments a JOIN Messages m ON m.Id = a.MessageId
            WHERE m.Status IN ({sent}, {failed}, {suppressed})
              AND m.FinishedAt IS NOT NULL AND m.FinishedAt <= {finishedAtOrBefore}
            """, ct);
        return await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE Messages SET Subject = '', HtmlBody = NULL, TextBody = NULL
            WHERE Status IN ({sent}, {failed}, {suppressed})
              AND FinishedAt IS NOT NULL AND FinishedAt <= {finishedAtOrBefore}
              AND (Subject <> '' OR HtmlBody IS NOT NULL OR TextBody IS NOT NULL)
            """, ct);
    }

    public async Task<int> DeleteAsync(DateTimeOffset finishedAtOrBefore, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var sent = nameof(MessageStatus.Sent);
        var failed = nameof(MessageStatus.Failed);
        var suppressed = nameof(MessageStatus.Suppressed);
        return await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM Messages
            WHERE Status IN ({sent}, {failed}, {suppressed})
              AND FinishedAt IS NOT NULL AND FinishedAt <= {finishedAtOrBefore}
            """, ct);
    }
}
