namespace Mailgate.Core.Domains;

/// <summary>What mailgate would do with a record (DOM-004).</summary>
public enum DnsAction
{
    /// <summary>The zone has it already.</summary>
    Present,

    Add,

    /// <summary>The existing SPF record gets the missing terms (DOM-006).</summary>
    Update,

    /// <summary>The zone's own DMARC record stays as it is (DOM-007).</summary>
    Kept,

    /// <summary>It cannot be added without changing or removing something else, so it is left to the owner.</summary>
    Conflict,
}

/// <summary>A record one provider asks for.</summary>
public sealed record ProviderRecord(string Provider, RequiredRecord Required);

/// <summary>One line of the plan: the record (full name, comparable value), why, who asked, what happens, and a note for the owner.</summary>
public sealed record DnsPlanItem(DnsAction Action, DnsRecord Record, string Purpose, IReadOnlyList<string> Providers, string? Note = null, string? ExistingId = null);

public sealed record DnsPlan(IReadOnlyList<DnsPlanItem> Items)
{
    public static DnsPlan Empty { get; } = new([]);

    /// <summary>How many records applying the plan adds or changes.</summary>
    public int Changes => Items.Count(i => i.Action is DnsAction.Add or DnsAction.Update);
}

/// <summary>
/// Compares the records the providers ask for with what the zone holds, by the rules of domains.md (DOM-004 to DOM-009). It never plans to
/// delete a record or change one other than the SPF record.
/// </summary>
public static class DnsPlanner
{
    public const int MaxSpfLookups = 10;

    private const string Spf = "v=spf1";

    public static DnsPlan Plan(string domain, IReadOnlyList<ProviderRecord> needed, IReadOnlyList<ZoneRecord> existing)
    {
        var zone = existing
            .Select(r => new Held(r.Id, DnsNames.Normalise(new DnsRecord(r.Type, r.Name, r.Value, r.Priority), domain)))
            .ToList();

        var wanted = needed
            .Select(n => (n.Provider, n.Required.Purpose, Record: DnsNames.Normalise(n.Required.Record, domain)))
            .ToList();

        var items = new List<DnsPlanItem>();
        var spfNames = new List<string>();
        var dmarcNames = new List<string>();

        foreach (var group in wanted.GroupBy(w => w.Record, RecordComparer.Instance))
        {
            var record = group.Key;
            var providers = Distinct(group.Select(g => g.Provider));
            var purpose = group.First().Purpose;

            if (IsDmarc(record))
            {
                if (!dmarcNames.Contains(record.Name))
                {
                    dmarcNames.Add(record.Name);
                }

                continue;
            }

            if (record.Type == "TXT" && IsSpf(record.Value, purpose))
            {
                if (!spfNames.Contains(record.Name))
                {
                    spfNames.Add(record.Name);
                }

                continue;
            }

            var item = PlanOne(record, purpose, providers, zone);
            items.Add(item);
            if (item.Action == DnsAction.Add)
            {
                zone.Add(new Held(null, record));
            }
        }

        foreach (var name in spfNames)
        {
            var asks = wanted.Where(w => w.Record.Name == name && w.Record.Type == "TXT" && IsSpf(w.Record.Value, w.Purpose) && !IsDmarc(w.Record)).ToList();
            items.Add(PlanSpf(name, asks.Select(a => a.Record.Value).ToList(), Distinct(asks.Select(a => a.Provider)), zone));
        }

        foreach (var name in dmarcNames)
        {
            var asks = wanted.Where(w => w.Record.Name == name && IsDmarc(w.Record)).ToList();
            var first = asks[0];
            var providers = Distinct(asks.Select(a => a.Provider));
            var held = zone.Where(h => h.Record.Name == name).ToList();
            items.Add(held.Count > 0
                ? new DnsPlanItem(DnsAction.Kept, first.Record, first.Purpose, providers, $"Your own DMARC record is kept: {held[0].Record.Type} {held[0].Record.Value}")
                : new DnsPlanItem(DnsAction.Add, first.Record, first.Purpose, providers));
        }

        return new DnsPlan(items
            .OrderBy(i => i.Record.Name.Length == domain.Length ? 0 : 1)
            .ThenBy(i => i.Record.Name, StringComparer.Ordinal)
            .ThenBy(i => i.Record.Type, StringComparer.Ordinal)
            .ToList());
    }

    private static DnsPlanItem PlanOne(DnsRecord record, string purpose, IReadOnlyList<string> providers, List<Held> zone)
    {
        var at = zone.Where(h => h.Record.Name == record.Name).Select(h => h.Record).ToList();
        DnsPlanItem Conflict(string note) => new(DnsAction.Conflict, record, purpose, providers, note);
        DnsPlanItem Result(DnsAction action) => new(action, record, purpose, providers);

        switch (record.Type)
        {
            case "CNAME":
                if (at.Any(r => r.Type == "CNAME" && r.Value == record.Value))
                {
                    return Result(DnsAction.Present);
                }

                return at.Count > 0
                    ? Conflict($"{record.Name} already has {Describe(at)}; a CNAME cannot share its name.")
                    : Result(DnsAction.Add);

            case "TXT":
                if (at.Any(r => r.Type == "CNAME"))
                {
                    return Conflict($"{record.Name} is a CNAME; nothing else can share its name.");
                }

                if (at.Any(r => r.Type == "TXT" && r.Value == record.Value))
                {
                    return Result(DnsAction.Present);
                }

                return IsDkim(record) && at.Any(r => r.Type == "TXT")
                    ? Conflict($"{record.Name} already holds a different DKIM key.")
                    : Result(DnsAction.Add);

            case "MX":
                if (at.Any(r => r.Type == "CNAME"))
                {
                    return Conflict($"{record.Name} is a CNAME; nothing else can share its name.");
                }

                if (at.Any(r => r.Type == "MX" && r.Value == record.Value))
                {
                    return Result(DnsAction.Present);
                }

                return at.Any(r => r.Type == "MX")
                    ? Conflict($"{record.Name} keeps its own mail servers ({string.Join(", ", at.Where(r => r.Type == "MX").Select(r => r.Value))}).")
                    : Result(DnsAction.Add);

            default:
                return Conflict($"Mailgate does not add {record.Type} records; add it by hand if you want it.");
        }
    }

    private static DnsPlanItem PlanSpf(string name, IReadOnlyList<string> asked, IReadOnlyList<string> providers, List<Held> zone)
    {
        var terms = new List<string>();
        string? allTerm = null;
        foreach (var value in asked)
        {
            foreach (var term in Terms(value))
            {
                if (IsAll(term))
                {
                    allTerm ??= term;
                }
                else if (!terms.Contains(term, StringComparer.OrdinalIgnoreCase))
                {
                    terms.Add(term);
                }
            }
        }

        var at = zone.Where(h => h.Record.Name == name).ToList();
        var spfs = at.Where(h => h.Record.Type == "TXT" && h.Record.Value.StartsWith(Spf, StringComparison.OrdinalIgnoreCase)).ToList();

        if (spfs.Count > 1)
        {
            return new DnsPlanItem(DnsAction.Conflict, new DnsRecord("TXT", name, $"{Spf} {string.Join(' ', terms)} {allTerm ?? "~all"}"), "SPF", providers,
                $"{name} has {spfs.Count} SPF records; a domain may have only one. Merge them by hand first.");
        }

        if (spfs.Count == 0)
        {
            var added = new DnsRecord("TXT", name, $"{Spf} {string.Join(' ', terms)} {allTerm ?? "~all"}");
            if (at.Any(h => h.Record.Type == "CNAME"))
            {
                return new DnsPlanItem(DnsAction.Conflict, added, "SPF", providers, $"{name} is a CNAME; nothing else can share its name.");
            }

            zone.Add(new Held(null, added));
            return new DnsPlanItem(DnsAction.Add, added, "SPF", providers, LookupNote(added.Value));
        }

        var current = spfs[0];
        var existingTerms = Terms(current.Record.Value).ToList();
        var missing = terms.Where(t => !existingTerms.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count == 0)
        {
            return new DnsPlanItem(DnsAction.Present, current.Record, "SPF", providers);
        }

        var cut = existingTerms.FindIndex(t => IsAll(t) || t.StartsWith("redirect=", StringComparison.OrdinalIgnoreCase));
        if (cut < 0)
        {
            cut = existingTerms.Count;
        }

        existingTerms.InsertRange(cut, missing);
        var merged = new DnsRecord("TXT", name, $"{Spf} {string.Join(' ', existingTerms)}");
        return new DnsPlanItem(DnsAction.Update, merged, "SPF", providers, LookupNote(merged.Value), current.Id);
    }

    /// <summary>The terms after <c>v=spf1</c>; a value without it (a bare <c>include:…</c>) is all terms.</summary>
    private static IEnumerable<string> Terms(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !t.Equals(Spf, StringComparison.OrdinalIgnoreCase));

    private static string? LookupNote(string spf)
    {
        var lookups = Terms(spf).Count(t =>
        {
            var term = t.TrimStart('+', '-', '~', '?').ToLowerInvariant();
            return term.StartsWith("include:", StringComparison.Ordinal) || term.StartsWith("exists:", StringComparison.Ordinal)
                || term.StartsWith("redirect=", StringComparison.Ordinal)
                || term is "a" or "mx" or "ptr" || term.StartsWith("a:", StringComparison.Ordinal) || term.StartsWith("a/", StringComparison.Ordinal)
                || term.StartsWith("mx:", StringComparison.Ordinal) || term.StartsWith("mx/", StringComparison.Ordinal) || term.StartsWith("ptr:", StringComparison.Ordinal);
        });
        return lookups > MaxSpfLookups
            ? $"This SPF record makes {lookups} DNS lookups (more inside each include); above {MaxSpfLookups} receivers treat SPF as failed."
            : null;
    }

    private static bool IsAll(string term) => term.TrimStart('+', '-', '~', '?').Equals("all", StringComparison.OrdinalIgnoreCase);

    private static bool IsSpf(string value, string purpose) =>
        value.StartsWith(Spf, StringComparison.OrdinalIgnoreCase)
        || (purpose == "SPF" && value.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(t => t.Contains(':') || IsAll(t) || t is "a" or "mx"));

    private static bool IsDmarc(DnsRecord record) => record.Name.StartsWith("_dmarc.", StringComparison.Ordinal);

    private static bool IsDkim(DnsRecord record) => record.Name.Contains("._domainkey.", StringComparison.Ordinal);

    private static string Describe(IReadOnlyList<DnsRecord> records) =>
        string.Join(", ", records.Select(r => r.Type).Distinct()) + (records.Count == 1 ? " record" : " records");

    private static IReadOnlyList<string> Distinct(IEnumerable<string> providers) => providers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A record in the zone, or one the plan adds (no id), so later asks see it.</summary>
    private sealed record Held(string? Id, DnsRecord Record);

    /// <summary>The same record: type, name and priority equal, value equal (letter case counts for TXT only; targets are lower-case already).</summary>
    private sealed class RecordComparer : IEqualityComparer<DnsRecord>
    {
        public static readonly RecordComparer Instance = new();

        public bool Equals(DnsRecord? x, DnsRecord? y) =>
            x is not null && y is not null && x.Type == y.Type && x.Name == y.Name && x.Value == y.Value && x.Priority == y.Priority;

        public int GetHashCode(DnsRecord obj) => HashCode.Combine(obj.Type, obj.Name, obj.Value, obj.Priority);
    }
}
