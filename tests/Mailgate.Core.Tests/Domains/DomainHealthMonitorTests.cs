using Mailgate.Core.Alerts;
using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Sites;

namespace Mailgate.Core.Tests.Domains;

/// <summary>DOM-023 to DOM-025 and ALR-015: running the check, keeping the last result, alerting on new problems.</summary>
public class DomainHealthMonitorTests
{
    private const string Caller = "10.0.0.5";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);

    private readonly FakePublicDns _dns = new();
    private readonly InMemoryDomainHealthStore _store = new();
    private readonly InMemorySiteStore _sites = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly RecordingAlerts _alerts = new();
    private readonly FakeTime _time = new(Now);
    private readonly DomainHealthMonitor _monitor;

    public DomainHealthMonitorTests()
    {
        var providers = new InMemoryProviderStore();
        var roster = new ProviderRoster(providers, []);
        var admin = new DomainAdmin(providers, roster, [], _sites, new InMemoryDnsSettings(), new FakeDnsZones(), _audit, _time);
        _monitor = new DomainHealthMonitor(new DomainHealthCheck(admin, roster, _dns, _time), _store, admin, _alerts, _audit, _time);

        _sites.Put(new SiteRecord("a", "A", null, "hash-a", 60, [], true, Now, Now, "support@one.test"));
        _sites.Put(new SiteRecord("b", "B", null, "hash-b", 60, [], true, Now, Now, "support@two.test"));
        foreach (var domain in new[] { "one.test", "two.test" })
        {
            _dns.Txt(domain, "v=spf1 -all");
            _dns.Txt("_dmarc." + domain, "v=DMARC1; p=reject");
        }
    }

    [Fact]
    public async Task Every_known_domain_is_checked_and_its_result_stored()
    {
        _dns.Txt("_dmarc.two.test", "v=DMARC1; p=none");

        await _monitor.RunAllAsync();

        var reports = await _store.ListAsync();
        Assert.Equal(["one.test", "two.test"], reports.Select(r => r.Domain));
        Assert.All(reports, r => Assert.Equal(Now, r.CheckedAt));
        Assert.Empty(reports[0].Findings);
        Assert.Equal("dmarc-none", reports[1].Findings.Single().Code);
    }

    [Fact]
    public async Task A_new_warning_or_error_raises_one_alert_naming_the_domain_and_information_raises_none()
    {
        _dns.Txt("one.test", "v=spf1 -all", "v=spf1 ~all");
        _dns.Txt("_dmarc.two.test", "v=DMARC1; p=none");

        await _monitor.RunAllAsync();

        var alert = Assert.Single(_alerts.Raised);
        Assert.Equal(AlertKind.DomainProblem, alert.Kind);
        Assert.Equal("domain:one.test:spf-multiple", alert.Subject);
        Assert.Contains("one.test", alert.Title);
        Assert.Contains("SPF records", alert.Description);
    }

    [Fact]
    public async Task A_problem_that_is_still_there_is_not_alerted_again_but_a_new_or_worse_one_is()
    {
        _dns.Txt("_dmarc.one.test");
        await _monitor.RunAllAsync();
        _time.Set(Now.AddDays(1));
        await _monitor.RunAllAsync();
        Assert.Single(_alerts.Raised);

        _dns.Txt("one.test", "v=spf1 -all", "v=spf1 ~all");
        _time.Set(Now.AddDays(2));
        await _monitor.RunAllAsync();

        Assert.Equal(["domain:one.test:dmarc-missing", "domain:one.test:spf-multiple"], _alerts.Raised.Select(a => a.Subject));
        Assert.Equal(Now.AddDays(2), (await _store.GetAsync("one.test"))!.CheckedAt);
    }

    [Fact]
    public async Task A_problem_that_went_away_and_came_back_is_alerted_again()
    {
        _dns.Txt("_dmarc.one.test");
        await _monitor.RunAllAsync();
        _dns.Txt("_dmarc.one.test", "v=DMARC1; p=reject");
        await _monitor.RunAllAsync();
        _dns.Txt("_dmarc.one.test");
        await _monitor.RunAllAsync();

        Assert.Equal(2, _alerts.Raised.Count);
    }

    [Fact]
    public async Task Check_now_checks_one_domain_stores_it_and_is_audited()
    {
        _dns.Txt("_dmarc.two.test");

        var report = await _monitor.CheckNowAsync("Two.Test", Caller);

        Assert.Equal("two.test", report.Domain);
        Assert.Equal("dmarc-missing", report.Findings.Single().Code);
        Assert.NotNull(await _store.GetAsync("two.test"));
        Assert.Null(await _store.GetAsync("one.test"));
        Assert.Single(_alerts.Raised);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("domain.checked", "two.test", Caller), (entry.Action, entry.Target, entry.Address));
    }

    [Fact]
    public async Task The_loop_waits_first_then_runs_every_interval_and_retries_a_failed_run_an_hour_later()
    {
        var runs = 0;
        var errors = new List<Exception>();
        using var stop = new CancellationTokenSource();
        var delayer = new CountingDelayer(stop, after: 4);
        var loop = new PeriodicLoop(
            _ =>
            {
                runs++;
                return runs == 2 ? throw new InvalidOperationException("db down") : Task.CompletedTask;
            },
            TimeSpan.FromMinutes(2),
            TimeSpan.FromHours(24),
            TimeSpan.FromHours(1),
            delayer,
            errors.Add);

        await loop.RunAsync(stop.Token);

        Assert.Equal([TimeSpan.FromMinutes(2), TimeSpan.FromHours(24), TimeSpan.FromHours(1), TimeSpan.FromHours(24)], delayer.Delays);
        Assert.Equal(3, runs);
        Assert.Equal("db down", Assert.Single(errors).Message);
    }

    private sealed class CountingDelayer(CancellationTokenSource stop, int after) : IDelayer
    {
        public List<TimeSpan> Delays { get; } = [];

        public Task DelayAsync(TimeSpan delay, CancellationToken ct = default)
        {
            Delays.Add(delay);
            if (Delays.Count >= after)
            {
                stop.Cancel();
            }

            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAlerts : IAlertSink
    {
        public List<Alert> Raised { get; } = [];

        public bool Enabled => true;

        public void Raise(Alert alert) => Raised.Add(alert);
    }
}
