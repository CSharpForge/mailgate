using System.Data;
using System.Data.Common;
using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Mailgate.Infrastructure.Queue;

/// <summary>SQL Server queue. Each call uses its own short-lived context, so one instance can be shared by all workers.</summary>
public sealed class SqlMessageStore(IDbContextFactory<MailgateDbContext> factory, TimeSpan leaseTimeout)
    : IMessageEnqueuer, IMessageWorkQueue, IMessageReader
{
    // One statement picks and locks the next row (skipping rows other workers hold) and marks it Sending,
    // so two workers can never take the same message. A Sending row whose lease ran out is picked up again.
    private const string ClaimSql = """
        WITH next AS (
            SELECT TOP (1) *
            FROM Messages WITH (ROWLOCK, UPDLOCK, READPAST)
            WHERE (Status = @queued AND NextAttemptAt <= @now)
               OR (Status = @sending AND ClaimedAt <= @staleBefore)
            ORDER BY NextAttemptAt
        )
        UPDATE next SET Status = @sending, ClaimedAt = @now
        OUTPUT inserted.Id;
        """;

    public async Task EnqueueAsync(QueuedMessage message, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        ctx.Messages.Add(message);
        ctx.MessageRecipients.AddRange(message.Recipients.Select(r => new RecipientRow
        {
            MessageId = message.Id,
            Position = r.Position,
            Address = r.Address,
            Kind = r.Kind,
            Suppressed = r.Suppressed,
        }));
        ctx.MessageAttachments.AddRange(message.Email.Files.Select((a, i) => new AttachmentRow
        {
            MessageId = message.Id,
            Position = i,
            FileName = a.FileName,
            ContentType = a.ContentType,
            Content = a.Content,
        }));
        try
        {
            await ctx.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (message.IdempotencyKey is not null && IsUniqueViolation(ex))
        {
            throw new DuplicateIdempotencyKeyException(message.SiteId, message.IdempotencyKey);
        }
    }

    public async Task<QueuedMessage?> FindByIdempotencyKeyAsync(string siteId, string key, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        return await ctx.Messages.AsNoTracking().SingleOrDefaultAsync(m => m.SiteId == siteId && m.IdempotencyKey == key, ct);
    }

    // SQL Server error numbers for a duplicate key in a unique index (2601) or unique constraint (2627).
    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 };

    public async Task<QueuedMessage?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var message = await ctx.Messages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct);
        return message is null ? null : await WithPartsAsync(ctx, message, ct);
    }

    /// <summary>Loads the recipients and files the message row does not hold (QUE-033).</summary>
    internal static async Task<QueuedMessage> WithPartsAsync(MailgateDbContext ctx, QueuedMessage message, CancellationToken ct)
    {
        var recipients = await ctx.MessageRecipients.AsNoTracking().Where(r => r.MessageId == message.Id).OrderBy(r => r.Position).ToListAsync(ct);
        var files = await ctx.MessageAttachments.AsNoTracking().Where(a => a.MessageId == message.Id).OrderBy(a => a.Position)
            .Select(a => new EmailAttachment(a.FileName, a.ContentType, a.Content)).ToListAsync(ct);
        message.Restore(recipients.Select(ToRecipient), files);
        return message;
    }

    internal static MessageRecipient ToRecipient(RecipientRow row)
    {
        var recipient = new MessageRecipient(row.Position, row.Address, row.Kind, row.Suppressed);
        recipient.SetProviderMessageId(row.ProviderMessageId);
        if (row.Delivery is { } state)
        {
            recipient.ApplyDelivery(state, row.DeliveryDetail, row.DeliveryUpdatedAt ?? DateTimeOffset.MinValue);
        }

        return recipient;
    }

    public async Task<QueuedMessage?> ClaimNextAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();

        var connection = ctx.Database.GetDbConnection();
        await connection.OpenAsync(ct);
        Guid? id;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = ClaimSql;
            AddParameter(command, "@queued", DbType.String, nameof(MessageStatus.Queued));
            AddParameter(command, "@sending", DbType.String, nameof(MessageStatus.Sending));
            AddParameter(command, "@now", DbType.DateTimeOffset, now);
            AddParameter(command, "@staleBefore", DbType.DateTimeOffset, now - leaseTimeout);
            id = await command.ExecuteScalarAsync(ct) as Guid?;
        }

        return id is null
            ? null
            : await WithPartsAsync(ctx, await ctx.Messages.AsNoTracking().SingleAsync(m => m.Id == id, ct), ct);
    }

    public Task MarkSentAsync(Guid id, string provider, DateTimeOffset at, string? providerMessageId = null, CancellationToken ct = default) =>
        MarkSentAsync(id, provider, at, providerMessageId, null, ct);

    /// <summary>Sent; each recipient sent to gets its own provider id, or the message's (DLV-009).</summary>
    public async Task MarkSentAsync(Guid id, string provider, DateTimeOffset at, string? providerMessageId, IReadOnlyDictionary<string, string>? recipientIds, CancellationToken ct = default)
    {
        var normalized = ProviderMessageIds.Normalize(providerMessageId);
        await UpdateAsync(
            id,
            m => m.SetProperty(x => x.Status, MessageStatus.Sent)
                .SetProperty(x => x.Provider, provider)
                .SetProperty(x => x.SentAt, at)
                .SetProperty(x => x.FinishedAt, at)
                .SetProperty(x => x.ProviderMessageId, normalized)
                .SetProperty(x => x.LastError, (string?)null),
            ct);

        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.MessageRecipients.Where(r => r.MessageId == id && !r.Suppressed).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.ProviderMessageId = ProviderMessageIds.Normalize(recipientIds?.GetValueOrDefault(row.Address.ToLowerInvariant())) ?? normalized;
        }

        await ctx.SaveChangesAsync(ct);
    }

    public async Task MarkRecipientsSuppressedAsync(Guid id, IReadOnlyCollection<int> positions, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        await ctx.MessageRecipients.Where(r => r.MessageId == id && positions.Contains(r.Position))
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Suppressed, true), ct);
    }

    public Task RescheduleAsync(Guid id, DateTimeOffset nextAttemptAt, int attempts, string? error, CancellationToken ct = default) =>
        UpdateAsync(
            id,
            m => m.SetProperty(x => x.Status, MessageStatus.Queued)
                .SetProperty(x => x.NextAttemptAt, nextAttemptAt)
                .SetProperty(x => x.Attempts, attempts)
                .SetProperty(x => x.LastError, Truncate(error)),
            ct);

    public Task MarkSuppressedAsync(Guid id, string detail, DateTimeOffset at, CancellationToken ct = default) =>
        UpdateAsync(
            id,
            m => m.SetProperty(x => x.Status, MessageStatus.Suppressed)
                .SetProperty(x => x.FinishedAt, at)
                .SetProperty(x => x.LastError, Truncate(detail)),
            ct);

    public Task MarkFailedAsync(Guid id, int attempts, string error, DateTimeOffset at, CancellationToken ct = default) =>
        UpdateAsync(
            id,
            m => m.SetProperty(x => x.Status, MessageStatus.Failed)
                .SetProperty(x => x.FinishedAt, at)
                .SetProperty(x => x.Attempts, attempts)
                .SetProperty(x => x.LastError, Truncate(error)),
            ct);

    private async Task UpdateAsync(
        Guid id,
        Action<UpdateSettersBuilder<QueuedMessage>> changes,
        CancellationToken ct)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.Messages.Where(m => m.Id == id).ExecuteUpdateAsync(changes, ct);
        if (rows == 0)
        {
            throw new InvalidOperationException($"Message {id} does not exist.");
        }
    }

    private static string? Truncate(string? error) =>
        error is { Length: > 1000 } ? error[..1000] : error;

    private static void AddParameter(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
