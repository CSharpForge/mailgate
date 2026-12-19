using Mailgate.Core.Providers;

namespace Mailgate.Core.Domains;

/// <summary>
/// One domain's health (domains.md DOM-019 to DOM-022): its SPF record, its DMARC record, the records each provider that has the domain asks
/// for, as public DNS shows them, and whether every provider that is listed to send for it has verified it. It changes nothing.
/// </summary>
public sealed class DomainHealthCheck(DomainAdmin admin, ProviderRoster roster, IPublicDns dns, TimeProvider time)
{
    public async Task<DomainHealthReport> CheckAsync(string domain, CancellationToken ct = default)
    {
        domain = domain.Trim().TrimEnd('.').ToLowerInvariant();
        var findings = new List<DomainFinding>();

        var spf = await SpfCheck.CheckAsync(dns, domain, ct);
        findings.AddRange(spf.Findings);
        findings.AddRange(await DmarcAsync(domain, ct));

        var listed = roster.Current.Domains;
        foreach (var row in await admin.StatusesAsync(domain, ct))
        {
            var status = row.Status;
            if (status is { State: DomainState.Failed })
            {
                findings.Add(new DomainFinding("provider-unchecked-" + row.Provider, FindingSeverity.Warning,
                    $"{row.DisplayName} could not be asked about {domain}: {status.Detail}"));
                continue;
            }

            var isListed = listed.GetValueOrDefault(row.Provider)?.Contains(domain, StringComparer.OrdinalIgnoreCase) == true;
            if (isListed && status is not null && status.State != DomainState.Verified)
            {
                findings.Add(new DomainFinding("provider-unverified-" + row.Provider, FindingSeverity.Error,
                    $"{row.DisplayName} is listed to send for {domain} but has not verified it, so it may refuse that mail. Check verification on this page."));
            }

            if (status is { State: DomainState.Pending or DomainState.Verified })
            {
                foreach (var required in status.Records)
                {
                    if (await RecordFindingAsync(domain, row, required.Record, spf.Record, ct) is { } finding)
                    {
                        findings.Add(finding);
                    }
                }
            }
        }

        // One finding per code: several providers asking for the same record that DNS could not show give one warning.
        var distinct = findings.GroupBy(f => f.Code, StringComparer.Ordinal).Select(g => g.First()).ToList();
        return new DomainHealthReport(domain, time.GetUtcNow(), distinct);
    }

    private async Task<IReadOnlyList<DomainFinding>> DmarcAsync(string domain, CancellationToken ct)
    {
        var name = "_dmarc." + domain;
        var lookup = await dns.LookupAsync(name, "TXT", ct);
        if (lookup.Status == DnsLookupStatus.Failed)
        {
            return [new DomainFinding("dmarc-unchecked", FindingSeverity.Warning, $"DMARC could not be checked: the DNS lookup of {name} failed ({lookup.Error}).")];
        }

        var records = lookup.Values.Where(v => v.TrimStart().StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase)).ToList();
        if (records.Count == 0)
        {
            return [new DomainFinding("dmarc-missing", FindingSeverity.Warning,
                $"{domain} has no DMARC record. Receivers such as Gmail and Yahoo expect one from senders: add a TXT record at {name}.")];
        }

        if (records.Count > 1)
        {
            return [new DomainFinding("dmarc-multiple", FindingSeverity.Error,
                $"{domain} has {records.Count} DMARC records. Receivers then ignore DMARC for it: keep one.")];
        }

        var policy = records[0].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Split('=', 2, StringSplitOptions.TrimEntries))
            .FirstOrDefault(t => t.Length == 2 && t[0].Equals("p", StringComparison.OrdinalIgnoreCase))?[1];
        return string.Equals(policy, "none", StringComparison.OrdinalIgnoreCase)
            ? [new DomainFinding("dmarc-none", FindingSeverity.Info,
                $"The DMARC policy of {domain} is p=none: receivers report on its mail but do not act on mail that fails. Move to quarantine once the reports look right.")]
            : [];
    }

    /// <summary>A finding about one record a provider asks for, or null when public DNS has it.</summary>
    private async Task<DomainFinding?> RecordFindingAsync(string domain, ProviderDomainRow row, DnsRecord asked, string? spfRecord, CancellationToken ct)
    {
        var record = DnsNames.Normalise(asked, domain);
        var missing = new DomainFinding($"record-missing-{row.Provider}-{record.Type}-{record.Name}", FindingSeverity.Error,
            $"{row.DisplayName} asks for a {record.Type} record at {record.Name} that public DNS does not have: {record.Value}");

        // DMARC: any DMARC record will do (DOM-007); the DMARC check above reports on it.
        if (record.Name.StartsWith("_dmarc.", StringComparison.Ordinal))
        {
            return null;
        }

        // SPF at the domain itself: found when the domain's one SPF record has every include the provider asks for. Without one record,
        // the SPF check reports.
        var isSpf = record.Type == "TXT" && SpfCheck.IsSpf(record.Value);
        if (isSpf && record.Name == domain)
        {
            return spfRecord is null || HasIncludes(spfRecord, record.Value) ? null : missing;
        }

        var lookup = await dns.LookupAsync(record.Name, record.Type, ct);
        if (lookup.Status == DnsLookupStatus.Failed)
        {
            return new DomainFinding($"dns-unchecked-{record.Type}-{record.Name}", FindingSeverity.Warning,
                $"The {record.Type} record at {record.Name} could not be checked: the DNS lookup failed ({lookup.Error}).");
        }

        // SPF at another name (such as a provider's bounce subdomain): found when that name has one SPF record with every include asked for.
        if (isSpf)
        {
            var records = lookup.Values.Where(SpfCheck.IsSpf).ToList();
            return records.Count == 1 && HasIncludes(records[0], record.Value) ? null : missing;
        }

        var found = record.Type == "TXT"
            ? lookup.Values.Any(v => WithoutSpaces(v) == WithoutSpaces(record.Value))
            : lookup.Values.Any(v => DnsNames.Target(v) == record.Value);
        return found ? null : missing;
    }

    /// <summary>Whether an SPF record has every <c>include</c> of the SPF value a provider asks for.</summary>
    private static bool HasIncludes(string spfRecord, string asked)
    {
        var have = SpfCheck.Terms(spfRecord).ToHashSet(StringComparer.Ordinal);
        return SpfCheck.Terms(asked).Where(t => t.StartsWith("include:", StringComparison.Ordinal)).All(have.Contains);
    }

    private static string WithoutSpaces(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
}
