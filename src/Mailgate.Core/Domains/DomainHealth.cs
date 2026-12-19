namespace Mailgate.Core.Domains;

/// <summary>How a public DNS lookup ended (domains.md DOM-018).</summary>
public enum DnsLookupStatus
{
    /// <summary>The name has records of the type asked for: they are in <see cref="DnsLookup.Values"/>.</summary>
    Found,

    /// <summary>The name exists but has no records of that type.</summary>
    NoRecords,

    /// <summary>The name does not exist (NXDOMAIN).</summary>
    NameMissing,

    /// <summary>The lookup could not be done: <see cref="DnsLookup.Error"/> says why.</summary>
    Failed,
}

/// <summary>
/// The records of one type at one name. TXT values are unquoted and joined (DOM-005); CNAME and MX values are their targets, lower case,
/// without a final dot.
/// </summary>
public sealed record DnsLookup(DnsLookupStatus Status, IReadOnlyList<string> Values, string? Error = null)
{
    public static DnsLookup Of(params string[] values) => new(values.Length == 0 ? DnsLookupStatus.NoRecords : DnsLookupStatus.Found, values);

    public static DnsLookup None { get; } = new(DnsLookupStatus.NoRecords, []);

    public static DnsLookup Missing { get; } = new(DnsLookupStatus.NameMissing, []);

    public static DnsLookup Fail(string error) => new(DnsLookupStatus.Failed, [], error);

    /// <summary>No records at all, whether the name exists or not: a void lookup for SPF (RFC 7208 section 4.6.4).</summary>
    public bool IsVoid => Status is DnsLookupStatus.NoRecords or DnsLookupStatus.NameMissing;
}

/// <summary>Public DNS as anyone on the internet sees it (DOM-018). Never throws, except when the caller cancels.</summary>
public interface IPublicDns
{
    /// <summary>The records of <paramref name="type"/> (<c>TXT</c>, <c>CNAME</c> or <c>MX</c>) at <paramref name="name"/>.</summary>
    Task<DnsLookup> LookupAsync(string name, string type, CancellationToken ct = default);
}

public enum FindingSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// One thing the health check found. <see cref="Code"/> identifies the problem for a domain (the same problem keeps the same code from one
/// check to the next, DOM-024); <see cref="Text"/> is for the owner.
/// </summary>
public sealed record DomainFinding(string Code, FindingSeverity Severity, string Text);

/// <summary>A domain's last health check (DOM-023).</summary>
public sealed record DomainHealthReport(string Domain, DateTimeOffset CheckedAt, IReadOnlyList<DomainFinding> Findings)
{
    /// <summary>The most serious finding, or null when there is nothing to report.</summary>
    public FindingSeverity? Worst => Findings.Count == 0 ? null : Findings.Max(f => f.Severity);
}

/// <summary>Where each domain's last result is kept (DOM-023): one per domain, replaced by the next.</summary>
public interface IDomainHealthStore
{
    Task<DomainHealthReport?> GetAsync(string domain, CancellationToken ct = default);

    Task<IReadOnlyList<DomainHealthReport>> ListAsync(CancellationToken ct = default);

    Task SaveAsync(DomainHealthReport report, CancellationToken ct = default);
}
