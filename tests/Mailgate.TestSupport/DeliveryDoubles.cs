using Mailgate.Core.Delivery;

namespace Mailgate.TestSupport;

/// <summary>Applies delivery reports to the messages of an <see cref="InMemoryWorkQueue"/>.</summary>
public sealed class InMemoryDeliveryStore(InMemoryWorkQueue queue) : IDeliveryStore
{
    public Task<DeliveryApplyResult> ApplyAsync(
        string provider,
        string providerMessageId,
        DeliveryState state,
        string? detail,
        DateTimeOffset at,
        CancellationToken ct = default)
    {
        var id = ProviderMessageIds.Normalize(providerMessageId);
        lock (queue.Gate)
        {
            var message = queue.Messages.FirstOrDefault(m => m.Provider == provider && m.ProviderMessageId == id);
            if (message is null)
            {
                return Task.FromResult(DeliveryApplyResult.NotFound);
            }

            return Task.FromResult(message.ApplyDelivery(state, detail, at) ? DeliveryApplyResult.Applied : DeliveryApplyResult.Ignored);
        }
    }
}
