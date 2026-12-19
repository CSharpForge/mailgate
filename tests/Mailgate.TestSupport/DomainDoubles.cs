using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;

namespace Mailgate.TestSupport;

/// <summary>
/// A provider's domain setup in memory. A domain is NotAdded until added; added domains are Pending with <see cref="Records"/> until
/// <see cref="VerifiesOnCheck"/> lets a check verify them. <see cref="Failure"/> makes every call fail with that reason; <see cref="Throws"/>
/// makes every call throw.
/// </summary>
public sealed class FakeDomainSetup(params RequiredRecord[] records) : IDomainSetup
{
    private readonly Dictionary<string, DomainState> _domains = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<RequiredRecord> Records { get; } = records;

    public bool VerifiesOnCheck { get; set; }

    public string? Failure { get; set; }

    public bool Throws { get; set; }

    public List<string> Calls { get; } = [];

    public void Have(string domain, DomainState state) => _domains[domain] = state;

    public Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Answer("get " + domain, () => Status(domain));

    public Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Answer("add " + domain, () =>
    {
        _domains.TryAdd(domain, DomainState.Pending);
        return Status(domain);
    });

    public Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Answer("verify " + domain, () =>
    {
        if (VerifiesOnCheck && _domains.ContainsKey(domain))
        {
            _domains[domain] = DomainState.Verified;
        }

        return Status(domain);
    });

    private Task<DomainStatus> Answer(string call, Func<DomainStatus> answer)
    {
        Calls.Add(call);
        if (Throws)
        {
            throw new InvalidOperationException("secret-in-exception-message");
        }

        return Task.FromResult(Failure is not null ? DomainStatus.Failed(Failure) : answer());
    }

    private DomainStatus Status(string domain) =>
        _domains.TryGetValue(domain, out var state) ? new DomainStatus(state, Records) : DomainStatus.NotAdded;
}

/// <summary>
/// A provider type that can set up domains when its optional <c>DomainKey</c> is stored (or always, with <paramref name="keyRequired"/>
/// false), handing out <paramref name="setup"/>. With <paramref name="canSetUp"/> false it is a dashboard-only provider.
/// </summary>
public sealed class FakeDomainAdapter(string name, FakeDomainSetup? setup = null, bool canSetUp = true, bool keyRequired = true) : IProviderAdapter
{
    public string Name { get; } = name;

    public string DisplayName => "Fake " + Name;

    public IReadOnlyList<ProviderField> Fields { get; } =
    [
        new("ApiKey", "API key", Secret: true),
        new("DomainKey", "Domain setup key", Secret: true, Optional: true),
    ];

    public QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Monthly);

    public bool HasWebhooks => false;

    public string? WebhookSecretHint => null;

    public FakeDomainSetup Setup { get; } = setup ?? new FakeDomainSetup();

    public bool CanSetUpDomains { get; } = canSetUp;

    public IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) => new ScriptedProvider(Name);

    public IWebhookReceiver CreateReceiver(string secret) => new StubWebhookReceiver(Name, secret);

    public IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        CanSetUpDomains && (!keyRequired || !string.IsNullOrEmpty(values.GetValueOrDefault("DomainKey"))) ? Setup : null;
}

/// <summary>The DNS host's token in memory.</summary>
public sealed class InMemoryDnsSettings : IDnsSettings
{
    public string? Token { get; set; }

    public Task<string?> GetTokenAsync(CancellationToken ct = default) => Task.FromResult(Token);

    public Task SetTokenAsync(string? token, CancellationToken ct = default)
    {
        Token = token;
        return Task.CompletedTask;
    }
}

/// <summary>
/// A DNS host in memory: zones by name and their records. Records added or updated are changed in place and remembered in
/// <see cref="Added"/> and <see cref="Updated"/>. <see cref="Failure"/> makes every call throw a <see cref="DnsZoneException"/>.
/// </summary>
public sealed class FakeDnsZones : IDnsZones, IDnsZonesFactory
{
    private int _next;

    public List<DnsZone> Zones { get; } = [];

    public List<(string Zone, ZoneRecord Record)> Records { get; } = [];

    public List<(DnsRecord Record, string Comment)> Added { get; } = [];

    public List<(string Id, DnsRecord Record)> Updated { get; } = [];

    public string? Failure { get; set; }

    public string? Token { get; private set; }

    public void Hold(string zone, string type, string name, string value, int? priority = null)
    {
        if (!Zones.Any(z => z.Name == zone))
        {
            Zones.Add(new DnsZone("zone-" + zone, zone));
        }

        Records.Add((zone, new ZoneRecord("rec-" + ++_next, type, name, value, priority)));
    }

    public IDnsZones Create(string token)
    {
        Token = token;
        return this;
    }

    public Task<DnsZone?> FindZoneAsync(string domain, CancellationToken ct = default)
    {
        Fail();
        var name = domain;
        while (name.Contains('.'))
        {
            var zone = Zones.FirstOrDefault(z => z.Name == name);
            if (zone is not null)
            {
                return Task.FromResult<DnsZone?>(zone);
            }

            name = name[(name.IndexOf('.') + 1)..];
        }

        return Task.FromResult<DnsZone?>(null);
    }

    public Task<IReadOnlyList<ZoneRecord>> ListAsync(DnsZone zone, string name, CancellationToken ct = default)
    {
        Fail();
        return Task.FromResult<IReadOnlyList<ZoneRecord>>(Records.Where(r => r.Zone == zone.Name && r.Record.Name == name).Select(r => r.Record).ToList());
    }

    public Task AddAsync(DnsZone zone, DnsRecord record, string comment, CancellationToken ct = default)
    {
        Fail();
        Added.Add((record, comment));
        Records.Add((zone.Name, new ZoneRecord("rec-" + ++_next, record.Type, record.Name, record.Value, record.Priority)));
        return Task.CompletedTask;
    }

    public Task UpdateAsync(DnsZone zone, string recordId, DnsRecord record, CancellationToken ct = default)
    {
        Fail();
        Updated.Add((recordId, record));
        var index = Records.FindIndex(r => r.Record.Id == recordId);
        Records[index] = (zone.Name, new ZoneRecord(recordId, record.Type, record.Name, record.Value, record.Priority));
        return Task.CompletedTask;
    }

    private void Fail()
    {
        if (Failure is not null)
        {
            throw new DnsZoneException(Failure);
        }
    }
}

/// <summary>Public DNS from a table. A name and type not in it has no records; every lookup is recorded.</summary>
public sealed class FakePublicDns : IPublicDns
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Name, string Type), DnsLookup> _answers = [];
    private readonly List<(string Name, string Type)> _asked = [];

    public IReadOnlyList<(string Name, string Type)> Asked
    {
        get
        {
            lock (_gate)
            {
                return _asked.ToList();
            }
        }
    }

    public void Set(string name, string type, DnsLookup answer)
    {
        lock (_gate)
        {
            _answers[(name.ToLowerInvariant(), type.ToUpperInvariant())] = answer;
        }
    }

    public void Txt(string name, params string[] values) => Set(name, "TXT", DnsLookup.Of(values));

    public void Cname(string name, string target) => Set(name, "CNAME", DnsLookup.Of(target));

    public void Mx(string name, params string[] targets) => Set(name, "MX", DnsLookup.Of(targets));

    public Task<DnsLookup> LookupAsync(string name, string type, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var key = (name.ToLowerInvariant(), type.ToUpperInvariant());
            _asked.Add(key);
            return Task.FromResult(_answers.GetValueOrDefault(key) ?? DnsLookup.None);
        }
    }
}

/// <summary>The last health result per domain, in memory.</summary>
public sealed class InMemoryDomainHealthStore : IDomainHealthStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DomainHealthReport> _reports = new(StringComparer.OrdinalIgnoreCase);

    public Task<DomainHealthReport?> GetAsync(string domain, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_reports.GetValueOrDefault(domain));
        }
    }

    public Task<IReadOnlyList<DomainHealthReport>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<DomainHealthReport>>(_reports.Values.OrderBy(r => r.Domain, StringComparer.Ordinal).ToList());
        }
    }

    public Task SaveAsync(DomainHealthReport report, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _reports[report.Domain] = report;
        }

        return Task.CompletedTask;
    }
}
