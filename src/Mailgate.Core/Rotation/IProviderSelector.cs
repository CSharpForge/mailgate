namespace Mailgate.Core.Rotation;

/// <summary>Provider rotation as the dispatcher sees it: pick a provider, then report what happened.</summary>
public interface IProviderSelector
{
    Task<ProviderChoice> SelectAsync(CancellationToken ct = default);

    /// <summary>
    /// Picks a provider that may send from <paramref name="fromAddress"/> (a message's own From address; null means the shared one).
    /// A selector that knows nothing of sending domains picks as <see cref="SelectAsync"/> does (provider-rotation.md ROT-015).
    /// </summary>
    Task<ProviderChoice> SelectForAsync(string? fromAddress, CancellationToken ct = default) => SelectAsync(ct);

    /// <summary>
    /// Picks a provider that may send from <paramref name="fromAddress"/> and has room for <paramref name="recipients"/> sends (ROT-017).
    /// A selector that does not count recipients picks as <see cref="SelectForAsync(string?, CancellationToken)"/> does.
    /// </summary>
    Task<ProviderChoice> SelectForAsync(string? fromAddress, int recipients, CancellationToken ct = default) => SelectForAsync(fromAddress, ct);

    Task RecordSentAsync(string provider, CancellationToken ct = default);

    /// <summary>Counts a message with <paramref name="recipients"/> recipients against the provider's quota (ROT-017).</summary>
    async Task RecordSentAsync(string provider, int recipients, CancellationToken ct = default)
    {
        for (var i = 0; i < recipients; i++)
        {
            await RecordSentAsync(provider, ct);
        }
    }

    Task ReportQuotaExceededAsync(string provider, CancellationToken ct = default);
}
