using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;

namespace Mailgate.Core.Tests.Domains;

/// <summary>DOM-020 to DOM-022: one domain's health, from public DNS and the providers' answers.</summary>
public class DomainHealthCheckTests
{
    private const string Domain = "example.test";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);

    private static readonly RequiredRecord Dkim = new(new DnsRecord("TXT", "a._domainkey", "v=DKIM1; k=rsa; p=ALPHA"), "DKIM");
    private static readonly RequiredRecord Spf = new(new DnsRecord("TXT", "@", "v=spf1 include:spf.alpha.test ~all"), "SPF");
    private static readonly RequiredRecord Dmarc = new(new DnsRecord("TXT", "_dmarc", "v=DMARC1; p=none"), "DMARC");
    private static readonly RequiredRecord ReturnPath = new(new DnsRecord("CNAME", "bounce", "Return.Beta.test."), "Return path");
    private static readonly RequiredRecord Inbound = new(new DnsRecord("MX", "bounce", "mx.beta.test", 10), "Bounces");
    private static readonly RequiredRecord SendSpf = new(new DnsRecord("TXT", "send", "v=spf1 include:spf.beta.test ~all"), "SPF");

    private readonly InMemoryProviderStore _store = new();
    private readonly FakePublicDns _dns = new();
    private readonly FakeDomainAdapter _alpha = new("alpha", new FakeDomainSetup(Dkim, Spf, Dmarc));
    private readonly FakeDomainAdapter _beta = new("beta", new FakeDomainSetup(ReturnPath, Inbound, SendSpf));
    private readonly FakeDomainAdapter _dashboard = new("dash", canSetUp: false);
    private readonly ProviderRoster _roster;
    private readonly DomainHealthCheck _check;

    public DomainHealthCheckTests()
    {
        IProviderAdapter[] adapters = [_alpha, _beta, _dashboard];
        _roster = new ProviderRoster(_store, adapters);
        var admin = new DomainAdmin(_store, _roster, adapters, new InMemorySiteStore(), new InMemoryDnsSettings(), new FakeDnsZones(), new InMemoryAuditLog(), new FakeTime(Now));
        _check = new DomainHealthCheck(admin, _roster, _dns, new FakeTime(Now));

        _dns.Txt(Domain, "v=spf1 include:spf.alpha.test include:spf.beta.test ~all");
        _dns.Txt("spf.alpha.test", "v=spf1 ip4:192.0.2.0/24 -all");
        _dns.Txt("spf.beta.test", "v=spf1 ip4:198.51.100.0/24 -all");
        _dns.Txt("_dmarc." + Domain, "v=DMARC1; p=quarantine; rua=mailto:dmarc@example.test");
        _dns.Txt("a._domainkey." + Domain, "v=DKIM1;k=rsa;p=ALPHA");
        _dns.Cname("bounce." + Domain, "return.beta.test");
        _dns.Mx("bounce." + Domain, "mx.beta.test");
        _dns.Txt("send." + Domain, "v=spf1 include:spf.beta.test ~all");
    }

    private async Task StoreAsync(string name, IReadOnlyList<string>? domains = null)
    {
        await _store.AddAsync(new ProviderSettings(name, new QuotaPolicy(100, QuotaWindow.Monthly), new Dictionary<string, string> { ["ApiKey"] = "k", ["DomainKey"] = "d" }, null, domains));
        await _roster.RefreshAsync();
    }

    private static IReadOnlyList<string> Codes(DomainHealthReport report) => report.Findings.Select(f => f.Code).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public async Task A_healthy_domain_has_no_findings_and_records_when_it_was_checked()
    {
        await StoreAsync("alpha", [Domain]);
        await StoreAsync("beta");
        await StoreAsync("dash");
        _alpha.Setup.Have(Domain, DomainState.Verified);
        _beta.Setup.Have(Domain, DomainState.Pending);

        var report = await _check.CheckAsync(Domain);

        Assert.Equal(Domain, report.Domain);
        Assert.Equal(Now, report.CheckedAt);
        Assert.Empty(report.Findings);
        Assert.Null(report.Worst);
    }

    [Fact]
    public async Task No_DMARC_record_is_a_warning_and_two_are_an_error()
    {
        _dns.Txt("_dmarc." + Domain, "something-else");
        var none = await _check.CheckAsync(Domain);
        _dns.Txt("_dmarc." + Domain, "v=DMARC1; p=reject", "v=DMARC1; p=none");
        var two = await _check.CheckAsync(Domain);

        Assert.Equal(("dmarc-missing", FindingSeverity.Warning), (none.Findings.Single().Code, none.Findings.Single().Severity));
        Assert.Equal(("dmarc-multiple", FindingSeverity.Error), (two.Findings.Single().Code, two.Findings.Single().Severity));
    }

    [Fact]
    public async Task A_DMARC_policy_of_none_is_information()
    {
        _dns.Txt("_dmarc." + Domain, "v=DMARC1;p=none; rua=mailto:x@example.test");

        var report = await _check.CheckAsync(Domain);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(("dmarc-none", FindingSeverity.Info), (finding.Code, finding.Severity));
        Assert.Equal(FindingSeverity.Info, report.Worst);
    }

    [Fact]
    public async Task A_record_a_provider_asks_for_that_is_not_in_public_DNS_is_an_error_naming_it()
    {
        await StoreAsync("alpha");
        await StoreAsync("beta");
        _alpha.Setup.Have(Domain, DomainState.Verified);
        _beta.Setup.Have(Domain, DomainState.Verified);
        _dns.Txt("a._domainkey." + Domain, "v=DKIM1; k=rsa; p=OTHER");
        _dns.Cname("bounce." + Domain, "somewhere.else.test");

        var report = await _check.CheckAsync(Domain);

        Assert.Equal(["record-missing-alpha-TXT-a._domainkey.example.test", "record-missing-beta-CNAME-bounce.example.test"], Codes(report));
        Assert.All(report.Findings, f => Assert.Equal(FindingSeverity.Error, f.Severity));
        Assert.Contains("Fake alpha", report.Findings[0].Text + report.Findings[1].Text);
    }

    [Fact]
    public async Task A_providers_SPF_include_missing_from_the_SPF_record_is_an_error()
    {
        await StoreAsync("alpha");
        _alpha.Setup.Have(Domain, DomainState.Pending);
        _dns.Txt(Domain, "v=spf1 include:spf.beta.test ~all");

        var report = await _check.CheckAsync(Domain);

        Assert.Equal(["record-missing-alpha-TXT-example.test"], Codes(report));
    }

    [Fact]
    public async Task An_SPF_record_asked_for_at_a_subdomain_is_looked_for_at_that_subdomain_not_the_domain()
    {
        await StoreAsync("beta");
        _beta.Setup.Have(Domain, DomainState.Verified);
        _dns.Txt(Domain, "v=spf1 include:spf.alpha.test ~all");

        var report = await _check.CheckAsync(Domain);

        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task A_providers_SPF_include_missing_at_the_subdomain_it_asks_for_is_an_error_naming_that_subdomain()
    {
        await StoreAsync("beta");
        _beta.Setup.Have(Domain, DomainState.Verified);
        _dns.Txt("send." + Domain, "v=spf1 include:spf.other.test ~all");

        var report = await _check.CheckAsync(Domain);

        Assert.Equal(["record-missing-beta-TXT-send.example.test"], Codes(report));
    }

    [Fact]
    public async Task A_failed_lookup_of_an_SPF_record_at_a_subdomain_is_a_warning()
    {
        await StoreAsync("beta");
        _beta.Setup.Have(Domain, DomainState.Verified);
        _dns.Set("send." + Domain, "TXT", DnsLookup.Fail("timeout"));

        var report = await _check.CheckAsync(Domain);

        Assert.Equal(["dns-unchecked-TXT-send.example.test"], Codes(report));
    }

    [Fact]
    public async Task Records_of_a_provider_that_has_not_added_the_domain_are_not_checked()
    {
        await StoreAsync("alpha");
        _dns.Txt("a._domainkey." + Domain);

        var report = await _check.CheckAsync(Domain);

        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task A_provider_listing_the_domain_without_having_verified_it_is_an_error()
    {
        await StoreAsync("alpha", [Domain]);
        await StoreAsync("beta", [Domain]);
        _alpha.Setup.Have(Domain, DomainState.Pending);

        var report = await _check.CheckAsync(Domain);

        Assert.Equal(["provider-unverified-alpha", "provider-unverified-beta"], Codes(report));
        Assert.All(report.Findings, f => Assert.Equal(FindingSeverity.Error, f.Severity));
    }

    [Fact]
    public async Task A_provider_that_cannot_be_asked_is_a_warning_and_nothing_else_is_said_about_it()
    {
        await StoreAsync("alpha", [Domain]);
        _alpha.Setup.Failure = "Fake alpha: 503";

        var report = await _check.CheckAsync(Domain);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(("provider-unchecked-alpha", FindingSeverity.Warning), (finding.Code, finding.Severity));
    }

    [Fact]
    public async Task A_failed_DNS_lookup_is_a_warning_not_a_missing_record()
    {
        await StoreAsync("beta");
        _beta.Setup.Have(Domain, DomainState.Verified);
        _dns.Set("bounce." + Domain, "CNAME", DnsLookup.Fail("timeout"));
        _dns.Set("_dmarc." + Domain, "TXT", DnsLookup.Fail("timeout"));

        var report = await _check.CheckAsync(Domain);

        Assert.Equal(["dmarc-unchecked", "dns-unchecked-CNAME-bounce.example.test"], Codes(report));
        Assert.All(report.Findings, f => Assert.Equal(FindingSeverity.Warning, f.Severity));
    }
}
