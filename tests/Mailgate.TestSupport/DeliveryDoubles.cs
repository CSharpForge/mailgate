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
        CancellationToken ct = default) => ApplyAsync(provider, providerMessageId, null, state, detail, at, ct);

    /// <summary>Like the SQL store (DLV-009): finds the message by its own id or a recipient's id, then lets the message apply it.</summary>
    public Task<DeliveryApplyResult> ApplyAsync(
        string provider,
        string providerMessageId,
        string? email,
        DeliveryState state,
        string? detail,
        DateTimeOffset at,
        CancellationToken ct = default)
    {
        var id = ProviderMessageIds.Normalize(providerMessageId);
        lock (queue.Gate)
        {
            var message = queue.Messages.FirstOrDefault(m => m.Provider == provider && m.ProviderMessageId == id)
                ?? queue.Messages.FirstOrDefault(m => m.Provider == provider && m.Recipients.Any(r => r.ProviderMessageId == id));
            if (message is null || id is null)
            {
                return Task.FromResult(DeliveryApplyResult.NotFound);
            }

            return Task.FromResult(message.ApplyDelivery(state, detail, at, email, id) ? DeliveryApplyResult.Applied : DeliveryApplyResult.Ignored);
        }
    }
}
