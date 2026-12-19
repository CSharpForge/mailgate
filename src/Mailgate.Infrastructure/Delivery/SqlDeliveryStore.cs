using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Delivery;

/// <summary>Applies delivery reports to messages. A state is only ever raised, even when reports arrive at the same time.</summary>
public sealed class SqlDeliveryStore(IDbContextFactory<MailgateDbContext> factory) : IDeliveryStore
{
    private const int Attempts = 5;

    public Task<DeliveryApplyResult> ApplyAsync(
        string provider,
        string providerMessageId,
        DeliveryState state,
        string? detail,
        DateTimeOffset at,
        CancellationToken ct = default) => ApplyAsync(provider, providerMessageId, null, state, detail, at, ct);

    /// <summary>
    /// DLV-005, DLV-006, DLV-009: finds the message by the message's id or a recipient's own id, applies the report to the recipient the
    /// address names (or to every recipient the id covers when it names none of them), then to the message.
    /// </summary>
    public async Task<DeliveryApplyResult> ApplyAsync(
        string provider,
        string providerMessageId,
        string? email,
        DeliveryState state,
        string? detail,
        DateTimeOffset at,
        CancellationToken ct = default)
    {
        var id = ProviderMessageIds.Normalize(providerMessageId);
        if (id is null)
        {
            return DeliveryApplyResult.NotFound;
        }

        var shortDetail = detail is { Length: > QueuedMessage.MaxDeliveryDetail } ? detail[..QueuedMessage.MaxDeliveryDetail] : detail;

        await using var ctx = factory.CreateDbContext();
        var messageId = await ctx.Messages.AsNoTracking()
            .Where(m => m.Provider == provider && m.ProviderMessageId == id)
            .Select(m => (Guid?)m.Id)
            .FirstOrDefaultAsync(ct)
            ?? await ctx.MessageRecipients.AsNoTracking()
                .Where(r => r.ProviderMessageId == id && ctx.Messages.Any(m => m.Id == r.MessageId && m.Provider == provider))
                .Select(r => (Guid?)r.MessageId)
                .FirstOrDefaultAsync(ct);
        if (messageId is not { } found)
        {
            return DeliveryApplyResult.NotFound;
        }

        var recipients = await ctx.MessageRecipients.AsNoTracking().Where(r => r.MessageId == found && !r.Suppressed).ToListAsync(ct);
        var covered = recipients.Where(r => r.ProviderMessageId == id).ToList();
        if (covered.Count == 0)
        {
            covered = recipients;
        }

        var named = string.IsNullOrWhiteSpace(email)
            ? []
            : covered.Where(r => string.Equals(r.Address, email.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var changed = false;
        foreach (var recipient in named.Count > 0 ? named : covered)
        {
            changed |= await RaiseRecipientAsync(ctx, recipient.MessageId, recipient.Position, state, shortDetail, at, ct);
        }

        changed |= await RaiseMessageAsync(ctx, found, state, shortDetail, at, ct);
        return changed ? DeliveryApplyResult.Applied : DeliveryApplyResult.Ignored;
    }

    // Each update only applies if nobody changed the state since it was read; otherwise it reads again and re-checks (DLV-006).
    private static async Task<bool> RaiseMessageAsync(MailgateDbContext ctx, Guid id, DeliveryState state, string? detail, DateTimeOffset at, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var previous = await ctx.Messages.AsNoTracking().Where(m => m.Id == id).Select(m => m.Delivery).FirstAsync(ct);
            if (!DeliveryStates.Supersedes(state, previous))
            {
                return false;
            }

            var rows = await ctx.Messages
                .Where(m => m.Id == id && m.Delivery == previous)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(m => m.Delivery, state)
                        .SetProperty(m => m.DeliveryDetail, detail)
                        .SetProperty(m => m.DeliveryUpdatedAt, at),
                    ct);
            if (rows == 1)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> RaiseRecipientAsync(MailgateDbContext ctx, Guid messageId, int position, DeliveryState state, string? detail, DateTimeOffset at, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var previous = await ctx.MessageRecipients.AsNoTracking()
                .Where(r => r.MessageId == messageId && r.Position == position).Select(r => r.Delivery).FirstAsync(ct);
            if (!DeliveryStates.Supersedes(state, previous))
            {
                return false;
            }

            var rows = await ctx.MessageRecipients
                .Where(r => r.MessageId == messageId && r.Position == position && r.Delivery == previous)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(r => r.Delivery, state)
                        .SetProperty(r => r.DeliveryDetail, detail)
                        .SetProperty(r => r.DeliveryUpdatedAt, at),
                    ct);
            if (rows == 1)
            {
                return true;
            }
        }

        return false;
    }
}
