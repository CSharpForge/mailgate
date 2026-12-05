namespace Mailgate.Core.Queue;

/// <summary>What the status endpoint needs from the queue: look a message up by id.</summary>
public interface IMessageReader
{
    Task<QueuedMessage?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>The site's message that was submitted with this idempotency key, if any.</summary>
    Task<QueuedMessage?> FindByIdempotencyKeyAsync(string siteId, string key, CancellationToken ct = default);
}
