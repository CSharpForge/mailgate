namespace Mailgate.Core.Queue;

/// <summary>The store refused a message because the site already has one with the same idempotency key.</summary>
public sealed class DuplicateIdempotencyKeyException(string siteId, string key)
    : Exception($"Site '{siteId}' already has a message with idempotency key '{key}'.");
