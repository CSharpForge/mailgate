namespace Mailgate.Core.Domains;

/// <summary>The domain's SPF record (null when it has none or several), the DNS lookups it costs, and what is wrong with it.</summary>
public sealed record SpfResult(string? Record, int Lookups, IReadOnlyList<DomainFinding> Findings);

/// <summary>
/// Checks a domain's SPF record as receivers evaluate it (domains.md DOM-019, RFC 7208 section 4.6.4): one record, at most 10 terms that make
/// DNS lookups counted through every include and redirect, every include and redirect target an SPF record, and at most 2 void lookups.
/// Each target is read once, but its lookups count every time it is included, as receivers evaluate it every time.
/// </summary>
public static class SpfCheck
{
    public const int MaxLookups = 10;
    public const int MaxVoidLookups = 2;

    /// <summary>Includes deeper than this are not followed; real records never come close, a loop is stopped before.</summary>
    private const int MaxDepth = 10;

    public static async Task<SpfResult> CheckAsync(IPublicDns dns, string domain, CancellationToken ct = default)
    {
        var top = await dns.LookupAsync(domain, "TXT", ct);
        if (top.Status == DnsLookupStatus.Failed)
        {
            return new SpfResult(null, 0, [Unchecked(domain, top.Error)]);
        }

        var records = top.Values.Where(IsSpf).ToList();
        if (records.Count == 0)
        {
            return new SpfResult(null, 0, [new DomainFinding("spf-missing", FindingSeverity.Warning,
                $"{domain} has no SPF record. Add one that includes every provider that sends for it.")]);
        }

        if (records.Count > 1)
        {
            return new SpfResult(null, 0, [new DomainFinding("spf-multiple", FindingSeverity.Error,
                $"{domain} has {records.Count} SPF records. Receivers treat that as an error and fail SPF: merge them into one.")]);
        }

        var walk = new Walk(dns, ct);
        var lookups = await walk.CountAsync(records[0], new HashSet<string>(StringComparer.Ordinal) { domain.ToLowerInvariant() }, 0);

        var findings = new List<DomainFinding>();
        foreach (var target in walk.WithoutSpf)
        {
            findings.Add(new DomainFinding("spf-include-" + target, FindingSeverity.Error,
                $"The SPF record of {domain} includes {target}, which has no SPF record. Receivers treat that as an error and fail SPF."));
        }

        if (walk.VoidLookups > MaxVoidLookups)
        {
            findings.Add(new DomainFinding("spf-void", FindingSeverity.Error,
                $"The SPF record of {domain} points at {walk.VoidLookups} names that have no records; above {MaxVoidLookups} receivers fail SPF."));
        }

        if (walk.Failed.Count > 0)
        {
            findings.Add(Unchecked(string.Join(", ", walk.Failed), null));
        }

        if (lookups > MaxLookups)
        {
            findings.Add(new DomainFinding("spf-lookups", FindingSeverity.Error,
                $"The SPF record of {domain} needs {lookups} DNS lookups; above {MaxLookups} receivers fail SPF. Remove includes of providers you no longer use."));
        }
        else if (lookups >= MaxLookups - 1)
        {
            findings.Add(new DomainFinding("spf-lookups", FindingSeverity.Warning,
                $"The SPF record of {domain} needs {lookups} DNS lookups, close to the limit of {MaxLookups}. One more include would make receivers fail SPF."));
        }

        return new SpfResult(records[0], lookups, findings);
    }

    /// <summary>A TXT value that is an SPF record: <c>v=spf1</c> alone or followed by a space, in any letter case.</summary>
    public static bool IsSpf(string value) =>
        value.Equals("v=spf1", StringComparison.OrdinalIgnoreCase) || value.StartsWith("v=spf1 ", StringComparison.OrdinalIgnoreCase);

    /// <summary>The terms of an SPF record after <c>v=spf1</c>, lower case, without their qualifier.</summary>
    public static IEnumerable<string> Terms(string record) =>
        record.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1)
            .Select(t => t.TrimStart('+', '-', '~', '?').ToLowerInvariant());

    private static DomainFinding Unchecked(string names, string? error) =>
        new("spf-unchecked", FindingSeverity.Warning, $"SPF could not be checked: the DNS lookup of {names} failed{(error is null ? "" : " (" + error + ")")}.");

    private static bool MakesLookup(string term) =>
        term is "a" or "mx" or "ptr"
        || term.StartsWith("a:", StringComparison.Ordinal) || term.StartsWith("a/", StringComparison.Ordinal)
        || term.StartsWith("mx:", StringComparison.Ordinal) || term.StartsWith("mx/", StringComparison.Ordinal)
        || term.StartsWith("ptr:", StringComparison.Ordinal) || term.StartsWith("exists:", StringComparison.Ordinal);

    private sealed class Walk(IPublicDns dns, CancellationToken ct)
    {
        private readonly Dictionary<string, DnsLookup> _read = new(StringComparer.Ordinal);

        public SortedSet<string> WithoutSpf { get; } = new(StringComparer.Ordinal);

        public SortedSet<string> Failed { get; } = new(StringComparer.Ordinal);

        public int VoidLookups { get; private set; }

        public async Task<int> CountAsync(string record, IReadOnlySet<string> stack, int depth)
        {
            var count = 0;
            foreach (var term in Terms(record))
            {
                string? target = null;
                if (term.StartsWith("include:", StringComparison.Ordinal))
                {
                    target = term["include:".Length..];
                }
                else if (term.StartsWith("redirect=", StringComparison.Ordinal))
                {
                    target = term["redirect=".Length..];
                }
                else if (MakesLookup(term))
                {
                    count++;
                    continue;
                }
                else
                {
                    continue;
                }

                count++;
                target = target.TrimEnd('.');
                if (target.Length == 0 || target.Contains('%', StringComparison.Ordinal) || stack.Contains(target) || depth >= MaxDepth)
                {
                    continue;
                }

                var spf = await ReadAsync(target);
                if (spf is not null)
                {
                    count += await CountAsync(spf, new HashSet<string>(stack, StringComparer.Ordinal) { target }, depth + 1);
                }
            }

            return count;
        }

        /// <summary>The target's SPF record, read once; null (and noted) when it has none or could not be read.</summary>
        private async Task<string?> ReadAsync(string target)
        {
            if (!_read.TryGetValue(target, out var lookup))
            {
                lookup = await dns.LookupAsync(target, "TXT", ct);
                _read[target] = lookup;
                if (lookup.Status == DnsLookupStatus.Failed)
                {
                    Failed.Add(target);
                }
                else if (lookup.IsVoid)
                {
                    VoidLookups++;
                }
            }

            if (lookup.Status == DnsLookupStatus.Failed)
            {
                return null;
            }

            var spf = lookup.Values.FirstOrDefault(IsSpf);
            if (spf is null)
            {
                WithoutSpf.Add(target);
            }

            return spf;
        }
    }
}
