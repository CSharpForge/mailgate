namespace Mailgate.Core.Domains;

/// <summary>A DNS zone at the DNS host: its id there and its name (the domain it is for).</summary>
public sealed record DnsZone(string Id, string Name);

/// <summary>A record as the zone holds it, with the DNS host's id for it.</summary>
public sealed record ZoneRecord(string Id, string Type, string Name, string Value, int? Priority = null);

/// <summary>
/// The DNS host (Cloudflare) as the Domains page uses it: find a domain's zone, read the records at a name, add a record, change a record.
/// It never deletes (DOM-016). Failures are thrown as <see cref="DnsZoneException"/> with a message for the owner that holds no credential.
/// </summary>
public interface IDnsZones
{
    /// <summary>The zone the domain belongs to: the domain's own, or the nearest parent's. Null when the token can see none.</summary>
    Task<DnsZone?> FindZoneAsync(string domain, CancellationToken ct = default);

    /// <summary>Every record at exactly this full name.</summary>
    Task<IReadOnlyList<ZoneRecord>> ListAsync(DnsZone zone, string name, CancellationToken ct = default);

    Task AddAsync(DnsZone zone, DnsRecord record, string comment, CancellationToken ct = default);

    Task UpdateAsync(DnsZone zone, string recordId, DnsRecord record, CancellationToken ct = default);
}

/// <summary>Builds the DNS host client for a stored token.</summary>
public interface IDnsZonesFactory
{
    IDnsZones Create(string token);
}

/// <summary>Where the DNS host's API token is kept, encrypted (DOM-013).</summary>
public interface IDnsSettings
{
    /// <summary>The token; null when none is set or it cannot be decrypted.</summary>
    Task<string?> GetTokenAsync(CancellationToken ct = default);

    /// <summary>Stores the token, or removes it when <paramref name="token"/> is null.</summary>
    Task SetTokenAsync(string? token, CancellationToken ct = default);
}

/// <summary>A refusal or failure of the DNS host, with a message for the owner.</summary>
public sealed class DnsZoneException(string message) : Exception(message);
