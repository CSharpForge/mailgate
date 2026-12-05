namespace Mailgate.Core.Rotation;

/// <summary>Provider rotation as the dispatcher sees it: pick a provider, then report what happened.</summary>
public interface IProviderSelector
{
    Task<ProviderChoice> SelectAsync(CancellationToken ct = default);

    Task RecordSentAsync(string provider, CancellationToken ct = default);

    Task ReportQuotaExceededAsync(string provider, CancellationToken ct = default);
}
