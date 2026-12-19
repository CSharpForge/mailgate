using Mailgate.Core.Admin;
using Mailgate.Core.Providers;
using Mailgate.Core.Sites;

namespace Mailgate.Core.Domains;

/// <summary>Whether mailgate can set up domains at a stored provider (DOM-002).</summary>
public enum DomainSupport
{
    /// <summary>Through the provider's API.</summary>
    Automatic,

    /// <summary>The adapter can, but a credential it needs (the domain setup key) is not stored.</summary>
    NoKey,

    /// <summary>The adapter cannot; the owner uses the provider's dashboard.</summary>
    Dashboard,

    /// <summary>The provider's stored values cannot be decrypted, or its type is no longer offered.</summary>
    Unavailable,
}

/// <summary>One stored provider on a domain's page: whether it can be set up here and, if so, its state.</summary>
public sealed record ProviderDomainRow(string Provider, string DisplayName, DomainSupport Support, DomainStatus? Status);

/// <summary>
/// A domain's page: the providers, the DNS plan, and what stops the plan from being applied (<see cref="DnsProblem"/>). Without a token the
/// plan holds the records to add by hand.
/// </summary>
public sealed record DomainView(string Domain, IReadOnlyList<ProviderDomainRow> Providers, DnsPlan Plan, bool HasToken, string? Zone, string? DnsProblem)
{
    public bool CanApply => HasToken && Zone is not null && DnsProblem is null && Plan.Changes > 0;
}

/// <summary>The outcome of an action on the Domains page: an error for the owner (nothing was changed then), and notes of what was done.</summary>
public sealed record DomainChange(string? Error, IReadOnlyList<string> Notes)
{
    public bool Succeeded => Error is null;

    public static DomainChange Ok(params string[] notes) => new(null, notes);

    public static DomainChange Refused(string error) => new(error, []);
}

/// <summary>
/// The rules behind the Domains page (docs/specs/domains.md): which domains to offer, each provider's state for a domain, adding the domain at
/// every provider, the DNS plan and applying it to the zone after a confirmation, checking verification, and the DNS host's token. Every
/// change is recorded in the audit log, never with a secret.
/// </summary>
public sealed class DomainAdmin(
    IProviderStore store,
    ProviderRoster roster,
    IEnumerable<IProviderAdapter> adapters,
    ISiteStore sites,
    IDnsSettings dns,
    IDnsZonesFactory zones,
    IAuditLog audit,
    TimeProvider time)
{
    public const int MinTokenLength = 20;
    public const int MaxTokenLength = 200;

    private readonly IReadOnlyList<IProviderAdapter> _adapters = adapters.ToList();

    /// <summary>The single domain in <paramref name="text"/>, by the rules of PRV-017; null when it is not exactly one domain name.</summary>
    public static string? ParseDomain(string? text)
    {
        var parsed = SendingDomains.Parse(text);
        return parsed.Error is null && parsed.Domains.Count == 1 ? parsed.Domains[0] : null;
    }

    /// <summary>The domains of every site's From address and of every provider's sending domains (DOM-001).</summary>
    public async Task<IReadOnlyList<string>> KnownDomainsAsync(CancellationToken ct = default)
    {
        var domains = (await sites.ListAsync(ct)).Select(s => SendingDomains.DomainOf(s.FromAddress)).ToList();
        domains.AddRange((await store.ListAsync(ct)).SelectMany(p => p.Domains ?? []));
        return domains
            .Where(d => d is not null && ParseDomain(d) is not null)
            .Select(d => d!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public async Task<bool> HasTokenAsync(CancellationToken ct = default) => await dns.GetTokenAsync(ct) is not null;

    /// <summary>Each provider's state for the domain (DOM-002) and the DNS plan (DOM-004).</summary>
    public async Task<DomainView> ViewAsync(string domain, CancellationToken ct = default) =>
        await PlanAsync(domain, await StatusesAsync(domain, ct), ct);

    /// <summary>Each stored provider's state for the domain (DOM-002), read from the providers; nothing is changed.</summary>
    public async Task<IReadOnlyList<ProviderDomainRow>> StatusesAsync(string domain, CancellationToken ct = default) =>
        await Task.WhenAll((await Setups(ct)).Select(async s => s.Row with
        {
            Status = s.Setup is null ? null : await Guard(() => s.Setup.GetAsync(domain, ct), ct),
        }));

    /// <summary>
    /// Adds the domain at the ticked providers that can set it up and do not have it yet, as long as the domain then has at most
    /// <see cref="SendingDomains.MaxProvidersPerDomain"/> providers (DOM-003, PRV-028). Refused, changing nothing, otherwise.
    /// </summary>
    public async Task<(DomainView View, DomainChange Change)> AddAsync(
        string domain, IReadOnlyCollection<string> chosen, string caller, CancellationToken ct = default)
    {
        var picked = new HashSet<string>(chosen.Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        if (picked.Count == 0)
        {
            return (await ViewAsync(domain, ct), DomainChange.Refused("Tick the providers to add the domain at."));
        }

        var stored = await store.ListAsync(ct);
        var current = new List<(ProviderDomainRow Row, IDomainSetup? Setup, DomainStatus? Status)>();
        foreach (var (row, setup) in await Setups(ct))
        {
            current.Add((row, setup, setup is null ? null : await Guard(() => setup.GetAsync(domain, ct), ct)));
        }

        // The domain's providers: those that list it (PRV-017) or have it at their side; then the ones this request would add.
        var has = current
            .Where(c => c.Status?.State is DomainState.Pending or DomainState.Verified
                || (stored.FirstOrDefault(p => string.Equals(p.Name, c.Row.Provider, StringComparison.OrdinalIgnoreCase))?.Domains ?? [])
                    .Contains(domain, StringComparer.OrdinalIgnoreCase))
            .Select(c => c.Row.Provider)
            .ToList();
        var adding = current
            .Where(c => c.Setup is not null && c.Status?.State == DomainState.NotAdded && picked.Contains(c.Row.Provider))
            .Select(c => c.Row.Provider)
            .Where(p => !has.Contains(p, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (has.Count + adding.Count > SendingDomains.MaxProvidersPerDomain)
        {
            var already = has.Count == 0 ? "" : $" It already has {string.Join(", ", has)}.";
            return (await PlanAsync(domain, [.. current.Select(c => c.Row with { Status = c.Status })], ct),
                DomainChange.Refused($"A domain may have at most {SendingDomains.MaxProvidersPerDomain} providers.{already}"));
        }

        var notes = new List<string>();
        var rows = new List<ProviderDomainRow>();
        foreach (var (row, setup, known) in current)
        {
            var status = known;
            if (setup is not null && adding.Contains(row.Provider, StringComparer.OrdinalIgnoreCase))
            {
                status = await Guard(() => setup.AddAsync(domain, ct), ct);
                if (status.State is DomainState.Pending or DomainState.Verified)
                {
                    await Record("domain.added", $"{row.Provider}: {domain}", caller, ct);
                    notes.Add($"Added at {row.DisplayName}.");
                }
            }

            rows.Add(row with { Status = status });
        }

        return (await PlanAsync(domain, rows, ct), DomainChange.Ok([.. notes]));
    }

    /// <summary>
    /// Works the plan out again and adds the records marked Add and updates the SPF record marked Update, nothing else (DOM-010, DOM-016).
    /// </summary>
    public async Task<(DomainView View, DomainChange Change)> ApplyAsync(string domain, bool confirmed, string caller, CancellationToken ct = default)
    {
        var view = await ViewAsync(domain, ct);
        if (!confirmed)
        {
            return (view, DomainChange.Refused("Tick the box to confirm the DNS changes."));
        }

        var token = await dns.GetTokenAsync(ct);
        if (token is null || view.Zone is null || view.DnsProblem is not null)
        {
            return (view, DomainChange.Refused(view.DnsProblem ?? "Set the Cloudflare token first."));
        }

        if (view.Plan.Changes == 0)
        {
            return (view, DomainChange.Ok("Nothing to change: every record is in place."));
        }

        var client = zones.Create(token);
        var notes = new List<string>();
        try
        {
            var zone = await client.FindZoneAsync(domain, ct) ?? throw new DnsZoneException($"Cloudflare has no zone for {domain} that this token can see.");
            foreach (var item in view.Plan.Items.Where(i => i.Action is DnsAction.Add or DnsAction.Update))
            {
                if (item.Action == DnsAction.Add)
                {
                    await client.AddAsync(zone, item.Record, $"Added by mailgate for {string.Join(", ", item.Providers)}", ct);
                    await Record("dns.record.added", $"{item.Record.Type} {item.Record.Name}", caller, ct);
                    notes.Add($"Added {item.Record.Type} {item.Record.Name}.");
                }
                else
                {
                    await client.UpdateAsync(zone, item.ExistingId!, item.Record, ct);
                    await Record("dns.record.updated", $"{item.Record.Type} {item.Record.Name}", caller, ct);
                    notes.Add($"Updated {item.Record.Type} {item.Record.Name}.");
                }
            }
        }
        catch (DnsZoneException ex)
        {
            return (await ViewAsync(domain, ct), new DomainChange("Cloudflare: " + ex.Message, notes));
        }

        return (await ViewAsync(domain, ct), DomainChange.Ok([.. notes]));
    }

    /// <summary>
    /// Asks every provider that has the domain to check it; a provider that reports it verified gets it in its sending domains (DOM-014).
    /// </summary>
    public async Task<(DomainView View, DomainChange Change)> VerifyAsync(string domain, string caller, CancellationToken ct = default)
    {
        var notes = new List<string>();
        var rows = new List<ProviderDomainRow>();
        var changed = false;
        foreach (var (row, setup) in await Setups(ct))
        {
            if (setup is null)
            {
                rows.Add(row);
                continue;
            }

            var status = await Guard(() => setup.GetAsync(domain, ct), ct);
            if (status.State == DomainState.Pending)
            {
                status = await Guard(() => setup.VerifyAsync(domain, ct), ct);
            }

            if (status.State == DomainState.Verified)
            {
                switch (await ListDomainAsync(row.Provider, domain, ct))
                {
                    case Listing.Added:
                        changed = true;
                        await Record("domain.verified", $"{row.Provider}: {domain}", caller, ct);
                        notes.Add($"{row.DisplayName} has verified {domain} and may now send for it.");
                        break;
                    case Listing.Full:
                        notes.Add($"{row.DisplayName} has verified {domain} but was not given it: "
                            + $"{SendingDomains.MaxProvidersPerDomain} providers send for it already.");
                        break;
                }
            }

            rows.Add(row with { Status = status });
        }

        if (changed)
        {
            await roster.RefreshAsync(ct);
        }

        return (await PlanAsync(domain, rows, ct), DomainChange.Ok([.. notes]));
    }

    /// <summary>Stores the DNS host's token (DOM-013). It is checked for form only; Cloudflare checks it on first use.</summary>
    public async Task<DomainChange> SetTokenAsync(string? token, string caller, CancellationToken ct = default)
    {
        var value = (token ?? string.Empty).Trim();
        if (value.Length is < MinTokenLength or > MaxTokenLength || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return DomainChange.Refused($"A Cloudflare API token is {MinTokenLength} to {MaxTokenLength} letters, digits, '-' and '_'.");
        }

        await dns.SetTokenAsync(value, ct);
        await Record("dns.token.set", "cloudflare", caller, ct);
        return DomainChange.Ok("The Cloudflare token is saved.");
    }

    public async Task<DomainChange> RemoveTokenAsync(string caller, CancellationToken ct = default)
    {
        await dns.SetTokenAsync(null, ct);
        await Record("dns.token.removed", "cloudflare", caller, ct);
        return DomainChange.Ok("The Cloudflare token is removed.");
    }

    private async Task<IReadOnlyList<(ProviderDomainRow Row, IDomainSetup? Setup)>> Setups(CancellationToken ct)
    {
        var result = new List<(ProviderDomainRow, IDomainSetup?)>();
        foreach (var stored in await store.ListAsync(ct))
        {
            var adapter = _adapters.FirstOrDefault(a => string.Equals(a.Name, stored.Name, StringComparison.OrdinalIgnoreCase));
            if (adapter is null || !stored.Readable || stored.Values is null)
            {
                result.Add((new ProviderDomainRow(stored.Name, adapter?.DisplayName ?? stored.Name, DomainSupport.Unavailable, null), null));
                continue;
            }

            if (!adapter.CanSetUpDomains)
            {
                result.Add((new ProviderDomainRow(stored.Name, adapter.DisplayName, DomainSupport.Dashboard, null), null));
                continue;
            }

            IDomainSetup? setup;
            try
            {
                setup = adapter.CreateDomainSetup(stored.Values);
            }
            catch (ArgumentException)
            {
                setup = null;
            }

            result.Add(setup is null
                ? (new ProviderDomainRow(stored.Name, adapter.DisplayName, DomainSupport.NoKey, null), null)
                : (new ProviderDomainRow(stored.Name, adapter.DisplayName, DomainSupport.Automatic, null), setup));
        }

        return result;
    }

    /// <summary>The plan from the records of every provider that has the domain, against the zone when a token is set (DOM-004, DOM-012).</summary>
    private async Task<DomainView> PlanAsync(string domain, IReadOnlyList<ProviderDomainRow> rows, CancellationToken ct)
    {
        var needed = rows
            .Where(r => r.Status is { State: DomainState.Pending or DomainState.Verified })
            .SelectMany(r => r.Status!.Records.Select(rec => new ProviderRecord(r.Provider, rec)))
            .ToList();

        var token = await dns.GetTokenAsync(ct);
        if (token is null)
        {
            return new DomainView(domain, rows, DnsPlanner.Plan(domain, needed, []), HasToken: false, Zone: null,
                "No Cloudflare token is set: add the records by hand, or set the token to let mailgate add them.");
        }

        try
        {
            var client = zones.Create(token);
            var zone = await client.FindZoneAsync(domain, ct);
            if (zone is null)
            {
                return new DomainView(domain, rows, DnsPlanner.Plan(domain, needed, []), HasToken: true, Zone: null,
                    $"Cloudflare has no zone for {domain} that this token can see.");
            }

            var existing = new List<ZoneRecord>();
            foreach (var name in needed.Select(n => DnsNames.Full(n.Required.Record.Name, domain)).Distinct(StringComparer.Ordinal))
            {
                existing.AddRange(await client.ListAsync(zone, name, ct));
            }

            return new DomainView(domain, rows, DnsPlanner.Plan(domain, needed, existing), HasToken: true, zone.Name, null);
        }
        catch (DnsZoneException ex)
        {
            return new DomainView(domain, rows, DnsPlanner.Plan(domain, needed, []), HasToken: true, Zone: null, "Cloudflare: " + ex.Message);
        }
    }

    private enum Listing { Unchanged, Added, Full }

    /// <summary>
    /// Adds the domain to a provider's sending domains when it is not listed and fewer than
    /// <see cref="SendingDomains.MaxProvidersPerDomain"/> providers list it (DOM-014, PRV-028).
    /// </summary>
    private async Task<Listing> ListDomainAsync(string provider, string domain, CancellationToken ct)
    {
        var all = await store.ListAsync(ct);
        var stored = all.FirstOrDefault(p => string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase));
        if (stored is not { Readable: true, Values: not null })
        {
            return Listing.Unchanged;
        }

        var domains = stored.Domains ?? [];
        if (domains.Contains(domain, StringComparer.OrdinalIgnoreCase))
        {
            return Listing.Unchanged;
        }

        if (all.Count(p => (p.Domains ?? []).Contains(domain, StringComparer.OrdinalIgnoreCase)) >= SendingDomains.MaxProvidersPerDomain)
        {
            return Listing.Full;
        }

        await store.UpdateAsync(new ProviderSettings(stored.Name, stored.Quota, stored.Values, stored.WebhookSecret, [.. domains, domain]), ct);
        return Listing.Added;
    }

    /// <summary>A provider's answer, or Failed when its setup broke its promise not to throw (DOM-015). Cancellation propagates.</summary>
    private static async Task<DomainStatus> Guard(Func<Task<DomainStatus>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // One provider's fault must not stop the page; its reason is not shown because it may hold a value.
        catch (Exception)
#pragma warning restore CA1031
        {
            return DomainStatus.Failed("Its answer could not be handled.");
        }
    }

    private Task Record(string action, string target, string caller, CancellationToken ct) =>
        audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), action, target, caller), ct);
}
