using System.Text;

namespace Mailgate.Core.Domains;

/// <summary>One DNS record: its type (TXT, CNAME, MX), full or relative name, value and, for MX, priority.</summary>
public sealed record DnsRecord(string Type, string Name, string Value, int? Priority = null);

/// <summary>A record a provider asks for, with what it is for (DKIM, SPF, DMARC, Return path, Ownership).</summary>
public sealed record RequiredRecord(DnsRecord Record, string Purpose);

/// <summary>Where a provider stands with one domain (domains.md DOM-002).</summary>
public enum DomainState
{
    NotAdded,

    /// <summary>Added, waiting for its DNS records to be found.</summary>
    Pending,

    Verified,

    /// <summary>The provider refused, failed or gave an answer that could not be read; <see cref="DomainStatus.Detail"/> says why.</summary>
    Failed,
}

/// <summary>A provider's answer about one domain: its state, the records it asks for, and a reason when it failed.</summary>
public sealed record DomainStatus(DomainState State, IReadOnlyList<RequiredRecord> Records, string? Detail = null)
{
    public static DomainStatus NotAdded { get; } = new(DomainState.NotAdded, []);

    public static DomainStatus Failed(string detail) => new(DomainState.Failed, [], detail);
}

/// <summary>
/// Sets up sending domains at one provider through its API (domains.md). Every method answers with a status and never throws, except
/// when the caller cancels.
/// </summary>
public interface IDomainSetup
{
    /// <summary>The domain's state and records; <see cref="DomainState.NotAdded"/> when the provider does not have it.</summary>
    Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default);

    /// <summary>Adds the domain, or reads it when the provider has it already.</summary>
    Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default);

    /// <summary>Asks the provider to check the domain's DNS records now, then reads its state.</summary>
    Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default);
}

/// <summary>Turns record names and values into one form, so what a provider asks for can be compared with what a zone holds (DOM-005).</summary>
public static class DnsNames
{
    /// <summary>
    /// The full, lower-case name without a final dot. <c>@</c> and an empty name are the domain itself; a name that is not the domain and
    /// does not end with it is relative to it.
    /// </summary>
    public static string Full(string? name, string domain)
    {
        var zone = domain.Trim().TrimEnd('.').ToLowerInvariant();
        var value = (name ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        if (value.Length == 0 || value == "@" || value == zone)
        {
            return zone;
        }

        return value.EndsWith("." + zone, StringComparison.Ordinal) ? value : value + "." + zone;
    }

    /// <summary>
    /// A TXT value without its quotes: <c>"a" "b"</c> (a long value split into quoted strings) becomes <c>ab</c>, and <c>\"</c> inside quotes a
    /// quote. A value without quotes is only trimmed.
    /// </summary>
    public static string TxtValue(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (!text.StartsWith('"'))
        {
            return text;
        }

        var result = new StringBuilder();
        var inside = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                inside = !inside;
            }
            else if (inside && c == '\\' && i + 1 < text.Length)
            {
                result.Append(text[++i]);
            }
            else if (inside)
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }

    /// <summary>A CNAME or MX target: trimmed, lower-case, without a final dot.</summary>
    public static string Target(string? value) => (value ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>The record with an upper-case type, a full name and its value in the form used for comparing.</summary>
    public static DnsRecord Normalise(DnsRecord record, string domain)
    {
        var type = record.Type.Trim().ToUpperInvariant();
        var value = type == "TXT" ? TxtValue(record.Value) : Target(record.Value);
        return new DnsRecord(type, Full(record.Name, domain), value, record.Priority);
    }
}
