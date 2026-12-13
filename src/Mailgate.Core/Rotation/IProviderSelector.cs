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

    Task RecordSentAsync(string provider, CancellationToken ct = default);

    Task ReportQuotaExceededAsync(string provider, CancellationToken ct = default);
}
