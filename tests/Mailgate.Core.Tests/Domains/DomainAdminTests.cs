using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;

namespace Mailgate.Core.Tests.Domains;

/// <summary>DOM-001 to DOM-003 and DOM-010 to DOM-016: the rules behind the Domains page.</summary>
public class DomainAdminTests
{
    private const string Caller = "10.0.0.5";
    private const string Domain = "example.test";
    private const string Token = "cf-token-0123456789abcdef";

    private static readonly RequiredRecord Dkim = new(new DnsRecord("TXT", "a._domainkey", "p=alpha"), "DKIM");
    private static readonly RequiredRecord Spf = new(new DnsRecord("TXT", "@", "v=spf1 include:spf.alpha.test ~all"), "SPF");
    private static readonly RequiredRecord ReturnPath = new(new DnsRecord("CNAME", "bounce", "return.beta.test"), "Return path");

    private readonly InMemoryProviderStore _store = new();
    private readonly InMemorySiteStore _sites = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly InMemoryDnsSettings _dns = new() { Token = Token };
    private readonly FakeDnsZones _zones = new();
    private readonly FakeDomainAdapter _alpha = new("alpha", new FakeDomainSetup(Dkim, Spf));
    private readonly FakeDomainAdapter _beta = new("beta", new FakeDomainSetup(ReturnPath));
    private readonly FakeDomainAdapter _gamma = new("gamma", new FakeDomainSetup(ReturnPath));
    private readonly FakeDomainAdapter _dashboard = new("dash", canSetUp: false);
    private readonly ProviderRoster _roster;
    private readonly DomainAdmin _admin;

    public DomainAdminTests()
    {
        IProviderAdapter[] adapters = [_alpha, _beta, _gamma, _dashboard];
        _roster = new ProviderRoster(_store, adapters);
        _admin = new DomainAdmin(_store, _roster, adapters, _sites, _dns, _zones, _audit, new FakeTime(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero)));
        _zones.Hold(Domain, "TXT", Domain, "\"v=spf1 include:_spf.mail.test ~all\"");
        _zones.Hold(Domain, "CNAME", "_dmarc." + Domain, "dmarc.mail.test");
    }

    private async Task StoreAsync(string name, bool withKey = true, IReadOnlyList<string>? domains = null)
    {
        var values = new Dictionary<string, string> { ["ApiKey"] = "send-key" };
        if (withKey)
        {
            values["DomainKey"] = "domain-key";
        }

        await _store.AddAsync(new ProviderSettings(name, new QuotaPolicy(100, QuotaWindow.Monthly), values, null, domains));
    }

    [Fact]
    public async Task Known_domains_come_from_the_site_from_addresses_and_provider_domains()
    {
        _sites.Put(new SiteRecord("a", "A", null, "hash-a", 60, [], true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "support@Site-A.test"));
        _sites.Put(new SiteRecord("b", "B", null, "hash-b", 60, [], true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        await StoreAsync("alpha", domains: ["listed.test", "shared.test"]);

        var domains = await _admin.KnownDomainsAsync();

        Assert.Equal(["listed.test", "shared.test", "site-a.test"], domains); // "shared.test" only as a provider's listed domain
    }

    [Theory]
    [InlineData("Example.TEST", "example.test")]
    [InlineData("a.test b.test", null)]
    [InlineData("not a domain", null)]
    [InlineData("x@example.test", null)]
    [InlineData("", null)]
    public void Only_one_domain_name_is_accepted(string text, string? expected) => Assert.Equal(expected, DomainAdmin.ParseDomain(text));

    [Fact]
    public async Task Each_provider_shows_whether_and_how_it_can_set_up_the_domain()
    {
        await StoreAsync("alpha");
        await StoreAsync("beta", withKey: false);
        await StoreAsync("dash");
        await StoreAsync("gone");
        _store.Unreadable.Add("gone");

        var view = await _admin.ViewAsync(Domain);

        Assert.Equal(
            [("alpha", DomainSupport.Automatic), ("beta", DomainSupport.NoKey), ("dash", DomainSupport.Dashboard), ("gone", DomainSupport.Unavailable)],
            view.Providers.Select(p => (p.Provider, p.Support)));
        Assert.Equal(DomainState.NotAdded, view.Providers[0].Status!.State);
        Assert.Null(view.Providers[1].Status);
        Assert.Empty(view.Plan.Items);
    }

    // DOM-003
    [Fact]
    public async Task Adding_adds_only_at_the_ticked_providers_and_audits_each()
    {
        await StoreAsync("alpha");
        await StoreAsync("beta");
        await StoreAsync("gamma");

        var (view, change) = await _admin.AddAsync(Domain, ["alpha", "gamma"], Caller);

        Assert.True(change.Succeeded);
        Assert.Contains("add " + Domain, _alpha.Setup.Calls);
        Assert.Contains("add " + Domain, _gamma.Setup.Calls);
        Assert.DoesNotContain("add " + Domain, _beta.Setup.Calls);
        Assert.Equal([DomainState.Pending, DomainState.NotAdded, DomainState.Pending], view.Providers.Select(p => p.Status!.State));
        Assert.Equal(["alpha: " + Domain, "gamma: " + Domain], _audit.Entries.Select(e => e.Target));
        Assert.All(_audit.Entries, e => Assert.Equal(("domain.added", Caller), (e.Action, e.Address)));
    }

    [Fact]
    public async Task Adding_with_no_provider_ticked_is_refused()
    {
        await StoreAsync("alpha");

        var (_, change) = await _admin.AddAsync(Domain, [], Caller);

        Assert.False(change.Succeeded);
        Assert.Contains("Tick", change.Error);
        Assert.DoesNotContain("add " + Domain, _alpha.Setup.Calls);
    }

    [Fact]
    public async Task Adding_a_third_provider_for_a_domain_is_refused_and_changes_nothing()
    {
        await StoreAsync("alpha", domains: [Domain]);
        await StoreAsync("beta");
        await StoreAsync("gamma");
        _beta.Setup.Have(Domain, DomainState.Verified);

        var (_, change) = await _admin.AddAsync(Domain, ["gamma"], Caller);

        Assert.False(change.Succeeded);
        Assert.Contains("at most 2 providers", change.Error);
        Assert.Contains("alpha", change.Error);
        Assert.Contains("beta", change.Error);
        Assert.DoesNotContain("add " + Domain, _gamma.Setup.Calls);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Ticking_two_providers_when_one_already_has_the_domain_is_refused()
    {
        await StoreAsync("alpha");
        await StoreAsync("beta");
        await StoreAsync("gamma");
        _alpha.Setup.Have(Domain, DomainState.Pending);

        var (_, change) = await _admin.AddAsync(Domain, ["beta", "gamma"], Caller);

        Assert.False(change.Succeeded);
        Assert.Empty(_audit.Entries);
    }

    // DOM-003: a provider that lists the domain but no longer has it at its side (a new account) may add it again.
    [Fact]
    public async Task A_ticked_provider_that_lists_the_domain_but_lacks_it_is_added_without_counting_twice()
    {
        await StoreAsync("alpha", domains: [Domain]);
        await StoreAsync("beta", domains: [Domain]);

        var (_, change) = await _admin.AddAsync(Domain, ["alpha"], Caller);

        Assert.True(change.Succeeded);
        Assert.Contains("add " + Domain, _alpha.Setup.Calls);
        Assert.Equal("alpha: " + Domain, Assert.Single(_audit.Entries).Target);
    }

    [Fact]
    public async Task A_ticked_provider_that_has_the_domain_already_or_cannot_set_it_up_is_left_alone()
    {
        await StoreAsync("alpha");
        await StoreAsync("dash");
        _alpha.Setup.Have(Domain, DomainState.Pending);

        var (_, change) = await _admin.AddAsync(Domain, ["alpha", "dash", "nobody"], Caller);

        Assert.True(change.Succeeded);
        Assert.DoesNotContain("add " + Domain, _alpha.Setup.Calls);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task The_plan_holds_every_providers_records_against_the_zone()
    {
        await StoreAsync("alpha");
        await StoreAsync("beta");
        _alpha.Setup.Have(Domain, DomainState.Pending);
        _beta.Setup.Have(Domain, DomainState.Verified);

        var view = await _admin.ViewAsync(Domain);

        Assert.Equal(Domain, view.Zone);
        Assert.True(view.CanApply);
        Assert.Equal(
            [(DnsAction.Update, "TXT", Domain), (DnsAction.Add, "TXT", "a._domainkey." + Domain), (DnsAction.Add, "CNAME", "bounce." + Domain)],
            view.Plan.Items.Select(i => (i.Action, i.Record.Type, i.Record.Name)));
        Assert.Equal(Token, _zones.Token);
    }

    [Fact]
    public async Task Without_a_token_the_plan_lists_the_records_to_add_by_hand_and_cannot_be_applied()
    {
        _dns.Token = null;
        await StoreAsync("alpha");
        _alpha.Setup.Have(Domain, DomainState.Pending);

        var view = await _admin.ViewAsync(Domain);
        var (_, change) = await _admin.ApplyAsync(Domain, confirmed: true, Caller);

        Assert.False(view.CanApply);
        Assert.Contains("by hand", view.DnsProblem);
        Assert.Equal(2, view.Plan.Items.Count);
        Assert.False(change.Succeeded);
        Assert.Empty(_zones.Added);
    }

    [Fact]
    public async Task Without_a_zone_for_the_domain_the_page_says_so()
    {
        await StoreAsync("alpha");
        _alpha.Setup.Have("other.test", DomainState.Pending);

        var view = await _admin.ViewAsync("other.test");

        Assert.Null(view.Zone);
        Assert.Contains("no zone", view.DnsProblem);
        Assert.False(view.CanApply);
    }

    [Fact]
    public async Task Applying_needs_the_box_ticked()
    {
        await StoreAsync("alpha");
        _alpha.Setup.Have(Domain, DomainState.Pending);

        var (_, change) = await _admin.ApplyAsync(Domain, confirmed: false, Caller);

        Assert.False(change.Succeeded);
        Assert.Empty(_zones.Added);
        Assert.Empty(_zones.Updated);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Applying_adds_and_updates_only_what_the_plan_says_and_audits_each_change()
    {
        await StoreAsync("alpha");
        await StoreAsync("beta");
        _alpha.Setup.Have(Domain, DomainState.Pending);
        _beta.Setup.Have(Domain, DomainState.Pending);
        var before = _zones.Records.Count;

        var (view, change) = await _admin.ApplyAsync(Domain, confirmed: true, Caller);

        Assert.True(change.Succeeded, change.Error);
        Assert.Equal(["a._domainkey." + Domain, "bounce." + Domain], _zones.Added.Select(a => a.Record.Name));
        Assert.Contains("alpha", _zones.Added[0].Comment);
        var update = Assert.Single(_zones.Updated);
        Assert.Equal("v=spf1 include:_spf.mail.test include:spf.alpha.test ~all", update.Record.Value);
        Assert.Equal(before + 2, _zones.Records.Count);
        Assert.Equal("dmarc.mail.test", _zones.Records.Single(r => r.Record.Name == "_dmarc." + Domain).Record.Value);
        Assert.Equal(
            ["dns.record.updated", "dns.record.added", "dns.record.added"],
            _audit.Entries.Select(e => e.Action));
        Assert.Contains(_audit.Entries, e => e.Target == "CNAME bounce." + Domain);
        Assert.Equal(0, view.Plan.Changes);
        Assert.All(view.Plan.Items, i => Assert.Equal(DnsAction.Present, i.Action));
    }

    [Fact]
    public async Task Applying_leaves_conflicts_and_an_existing_dmarc_alone()
    {
        var withDmarc = new FakeDomainAdapter("gamma", new FakeDomainSetup(
            new RequiredRecord(new DnsRecord("TXT", "_dmarc", "v=DMARC1; p=none"), "DMARC"),
            new RequiredRecord(new DnsRecord("CNAME", "@", "apex.gamma.test"), "Return path")));
        IProviderAdapter[] adapters = [withDmarc];
        var admin = new DomainAdmin(_store, new ProviderRoster(_store, adapters), adapters, _sites, _dns, _zones, _audit, TimeProvider.System);
        await StoreAsync("gamma");
        withDmarc.Setup.Have(Domain, DomainState.Pending);

        var (view, change) = await admin.ApplyAsync(Domain, confirmed: true, Caller);

        Assert.True(change.Succeeded);
        Assert.Contains("Nothing to change", change.Notes[0]);
        Assert.Equal([DnsAction.Conflict, DnsAction.Kept], view.Plan.Items.Select(i => i.Action));
        Assert.Empty(_zones.Added);
        Assert.Empty(_zones.Updated);
    }

    [Fact]
    public async Task A_cloudflare_error_is_shown_without_stopping_the_page()
    {
        await StoreAsync("alpha");
        _alpha.Setup.Have(Domain, DomainState.Pending);
        _zones.Failure = "Authentication error (code 10000).";

        var view = await _admin.ViewAsync(Domain);

        Assert.Equal("Cloudflare: Authentication error (code 10000).", view.DnsProblem);
        Assert.False(view.CanApply);
        Assert.Equal(2, view.Plan.Items.Count);
    }

    [Fact]
    public async Task A_provider_that_fails_or_throws_shows_failed_and_the_others_still_work()
    {
        await StoreAsync("alpha");
        await StoreAsync("beta");
        _alpha.Setup.Failure = "The key was refused or may not manage domains.";
        _beta.Setup.Throws = true;

        var view = await _admin.ViewAsync(Domain);

        Assert.Equal(DomainState.Failed, view.Providers[0].Status!.State);
        Assert.Equal("The key was refused or may not manage domains.", view.Providers[0].Status!.Detail);
        Assert.Equal(DomainState.Failed, view.Providers[1].Status!.State);
        Assert.DoesNotContain("secret", view.Providers[1].Status!.Detail);
        Assert.Empty(view.Plan.Items);
    }

    [Fact]
    public async Task Checking_lists_a_verified_domain_on_the_provider_and_refreshes_rotation()
    {
        await StoreAsync("alpha", domains: ["other.test"]);
        await StoreAsync("beta");
        _alpha.Setup.Have(Domain, DomainState.Pending);
        _alpha.Setup.VerifiesOnCheck = true;
        _beta.Setup.Have(Domain, DomainState.Pending);

        var (view, change) = await _admin.VerifyAsync(Domain, Caller);

        Assert.Contains("verify " + Domain, _alpha.Setup.Calls);
        Assert.Equal([DomainState.Verified, DomainState.Pending], view.Providers.Select(p => p.Status!.State));
        Assert.Equal(["other.test", Domain], _store.Providers.Single(p => p.Name == "alpha").Domains);
        Assert.Null(_store.Providers.Single(p => p.Name == "beta").Domains);
        Assert.Equal("send-key", _store.Providers.Single(p => p.Name == "alpha").Values["ApiKey"]);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("domain.verified", "alpha: " + Domain), (entry.Action, entry.Target));
        Assert.Single(change.Notes);
        Assert.Contains(Domain, _roster.Current.Domains["alpha"]);
    }

    // DOM-014, PRV-028
    [Fact]
    public async Task Checking_does_not_list_a_verified_domain_on_a_third_provider()
    {
        await StoreAsync("alpha", domains: [Domain]);
        await StoreAsync("beta", domains: [Domain]);
        await StoreAsync("gamma");
        _gamma.Setup.Have(Domain, DomainState.Pending);
        _gamma.Setup.VerifiesOnCheck = true;

        var (view, change) = await _admin.VerifyAsync(Domain, Caller);

        Assert.Equal(DomainState.Verified, view.Providers.Single(p => p.Provider == "gamma").Status!.State);
        Assert.Null(_store.Providers.Single(p => p.Name == "gamma").Domains);
        Assert.Empty(_audit.Entries);
        var note = Assert.Single(change.Notes);
        Assert.Contains("not given", note);
    }

    [Fact]
    public async Task Checking_again_does_not_list_or_audit_a_domain_twice()
    {
        await StoreAsync("alpha", domains: [Domain]);
        _alpha.Setup.Have(Domain, DomainState.Verified);

        var (_, change) = await _admin.VerifyAsync(Domain, Caller);

        Assert.Equal([Domain], _store.Providers.Single().Domains);
        Assert.Empty(_audit.Entries);
        Assert.Empty(change.Notes);
        Assert.DoesNotContain("verify " + Domain, _alpha.Setup.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("has spaces in it but is long enough")]
    [InlineData("has/slash/0123456789abcdef")]
    public async Task A_token_of_the_wrong_form_is_refused(string token)
    {
        _dns.Token = null;

        var change = await _admin.SetTokenAsync(token, Caller);

        Assert.False(change.Succeeded);
        Assert.Null(_dns.Token);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Setting_and_removing_the_token_is_audited_without_the_token()
    {
        _dns.Token = null;

        await _admin.SetTokenAsync("  " + Token + " ", Caller);
        Assert.Equal(Token, _dns.Token);
        Assert.True(await _admin.HasTokenAsync());

        await _admin.RemoveTokenAsync(Caller);
        Assert.Null(_dns.Token);

        Assert.Equal(["dns.token.set", "dns.token.removed"], _audit.Entries.Select(e => e.Action));
        Assert.All(_audit.Entries, e => Assert.DoesNotContain(Token, e.Target));
    }
}
