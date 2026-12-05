using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Delivery;

/// <summary>Applies delivery reports to messages. A state is only ever raised, even when reports arrive at the same time.</summary>
public sealed class SqlDeliveryStore(IDbContextFactory<MailgateDbContext> factory) : IDeliveryStore
{
    private const int Attempts = 5;

    public async Task<DeliveryApplyResult> ApplyAsync(
        string provider,
        string providerMessageId,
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
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var current = await ctx.Messages.AsNoTracking()
                .Where(m => m.Provider == provider && m.ProviderMessageId == id)
                .Select(m => new { m.Id, m.Delivery })
                .FirstOrDefaultAsync(ct);
            if (current is null)
            {
                return DeliveryApplyResult.NotFound;
            }

            if (!DeliveryStates.Supersedes(state, current.Delivery))
            {
                return DeliveryApplyResult.Ignored;
            }

            // Only update if nobody changed the state since we read it; otherwise read again and re-check.
            var previous = current.Delivery;
            var rows = await ctx.Messages
                .Where(m => m.Id == current.Id && m.Delivery == previous)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(m => m.Delivery, state)
                        .SetProperty(m => m.DeliveryDetail, shortDetail)
                        .SetProperty(m => m.DeliveryUpdatedAt, at),
                    ct);
            if (rows == 1)
            {
                return DeliveryApplyResult.Applied;
            }
        }

        return DeliveryApplyResult.Ignored;
    }
}
