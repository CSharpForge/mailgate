using Mailgate.Core.Domains;

namespace Mailgate.Core.Tests.Domains;

/// <summary>DOM-019: the domain's SPF record and the DNS lookups it costs receivers.</summary>
public class SpfCheckTests
{
    private const string Domain = "example.test";
    private readonly FakePublicDns _dns = new();

    private Task<SpfResult> CheckAsync() => SpfCheck.CheckAsync(_dns, Domain);

    private static string Codes(SpfResult result) => string.Join(",", result.Findings.Select(f => f.Code));

    [Fact]
    public async Task A_small_record_has_no_findings_and_is_returned()
    {
        _dns.Txt(Domain, "google-site-verification=abc", "v=spf1 include:spf.alpha.test mx ~all");
        _dns.Txt("spf.alpha.test", "v=spf1 ip4:192.0.2.0/24 -all");

        var result = await CheckAsync();

        Assert.Empty(result.Findings);
        Assert.Equal("v=spf1 include:spf.alpha.test mx ~all", result.Record);
        Assert.Equal(2, result.Lookups);
    }

    [Fact]
    public async Task No_SPF_record_is_a_warning()
    {
        _dns.Txt(Domain, "google-site-verification=abc");

        var result = await CheckAsync();

        var finding = Assert.Single(result.Findings);
        Assert.Equal(("spf-missing", FindingSeverity.Warning), (finding.Code, finding.Severity));
        Assert.Null(result.Record);
    }

    [Fact]
    public async Task Two_SPF_records_are_an_error()
    {
        _dns.Txt(Domain, "v=spf1 -all", "V=SPF1 include:spf.alpha.test -all");

        var finding = Assert.Single((await CheckAsync()).Findings);

        Assert.Equal(("spf-multiple", FindingSeverity.Error), (finding.Code, finding.Severity));
    }

    [Fact]
    public async Task Lookups_are_counted_recursively_9_or_10_is_a_warning_and_each_target_is_read_once()
    {
        // a, include:one, include:two, redirect = 4; one: include:shared + shared's mx = 2; two: include:shared + shared's mx + exists = 3;
        // last: ptr = 1. Receivers evaluate shared.test twice, so its lookups count twice, but mailgate reads it once.
        _dns.Txt(Domain, "v=spf1 a include:one.test include:two.test redirect=last.test");
        _dns.Txt("one.test", "v=spf1 include:shared.test -all");
        _dns.Txt("two.test", "v=spf1 include:shared.test exists:%{i}.x.test -all");
        _dns.Txt("shared.test", "v=spf1 mx -all");
        _dns.Txt("last.test", "v=spf1 ptr -all");

        var result = await CheckAsync();

        Assert.Equal(10, result.Lookups);
        Assert.Equal(1, _dns.Asked.Count(a => a == ("shared.test", "TXT")));
        Assert.Equal(("spf-lookups", FindingSeverity.Warning), (result.Findings.Single().Code, result.Findings.Single().Severity));
    }

    [Fact]
    public async Task More_than_ten_lookups_is_an_error()
    {
        var includes = string.Join(' ', Enumerable.Range(1, 11).Select(i => $"include:p{i}.test"));
        _dns.Txt(Domain, $"v=spf1 {includes} -all");
        foreach (var i in Enumerable.Range(1, 11))
        {
            _dns.Txt($"p{i}.test", "v=spf1 ip4:192.0.2.1 -all");
        }

        var result = await CheckAsync();

        Assert.Equal(11, result.Lookups);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(("spf-lookups", FindingSeverity.Error), (finding.Code, finding.Severity));
        Assert.Contains("11", finding.Text);
    }

    [Fact]
    public async Task Eight_lookups_have_no_finding()
    {
        var includes = string.Join(' ', Enumerable.Range(1, 8).Select(i => $"include:p{i}.test"));
        _dns.Txt(Domain, $"v=spf1 {includes} -all");
        foreach (var i in Enumerable.Range(1, 8))
        {
            _dns.Txt($"p{i}.test", "v=spf1 ip4:192.0.2.1 -all");
        }

        Assert.Empty((await CheckAsync()).Findings);
    }

    [Fact]
    public async Task An_include_target_without_an_SPF_record_is_an_error()
    {
        _dns.Txt(Domain, "v=spf1 include:gone.test -all");
        _dns.Txt("gone.test", "some-other-text");

        var result = await CheckAsync();

        Assert.Equal("spf-include-gone.test", Codes(result));
        Assert.Equal(FindingSeverity.Error, result.Findings.Single().Severity);
    }

    [Fact]
    public async Task More_than_two_void_lookups_is_an_error()
    {
        _dns.Txt(Domain, "v=spf1 include:v1.test include:v2.test include:v3.test -all");
        _dns.Set("v1.test", "TXT", DnsLookup.Missing);

        var result = await CheckAsync();

        Assert.Contains(result.Findings, f => f.Code == "spf-void" && f.Severity == FindingSeverity.Error);
        Assert.Contains(result.Findings, f => f.Code == "spf-include-v1.test");
    }

    [Fact]
    public async Task A_target_with_a_macro_is_counted_but_not_followed()
    {
        _dns.Txt(Domain, "v=spf1 include:%{d}.spf.test -all");

        var result = await CheckAsync();

        Assert.Equal(1, result.Lookups);
        Assert.Empty(result.Findings);
        Assert.DoesNotContain(_dns.Asked, a => a.Name.Contains('%'));
    }

    [Fact]
    public async Task A_failed_lookup_is_a_warning_that_says_the_check_could_not_be_done()
    {
        _dns.Set(Domain, "TXT", DnsLookup.Fail("timeout"));

        var finding = Assert.Single((await CheckAsync()).Findings);

        Assert.Equal(("spf-unchecked", FindingSeverity.Warning), (finding.Code, finding.Severity));
    }

    [Fact]
    public async Task A_loop_of_includes_ends()
    {
        _dns.Txt(Domain, "v=spf1 include:a.test -all");
        _dns.Txt("a.test", "v=spf1 include:b.test -all");
        _dns.Txt("b.test", "v=spf1 include:a.test -all");

        var result = await CheckAsync();

        Assert.Equal(3, result.Lookups);
    }
}
