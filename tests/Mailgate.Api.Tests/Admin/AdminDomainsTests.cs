using System.Net;
using Mailgate.Api.Tests.Data;
using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;
using Mailgate.Infrastructure.Dns;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgate.Api.Tests.Admin;

/// <summary>DOM-001 to DOM-004, DOM-010, DOM-013, DOM-014, DOM-017, DOM-023, DOM-025: the Domains pages, through the real pipeline and a real database.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminDomainsTests(SqlServerFixture sql)
{
    private const string Caller = "10.0.0.5";
    private const string Domain = "mail.example.test";
    private const string Token = "not-a-real-cloudflare-token-0123";
    private const string DomainPage = "/admin/domains/domain?name=" + Domain;

    private async Task<(AdminHarness Admin, HttpClient Browser)> StartAsync()
    {
        var admin = await AdminHarness.StartAsync(sql, domainProviders: ["alpha", "beta"]);
        var owner = await admin.CompleteSetupAsync();
        return (admin, await admin.SignInAsync(owner, Caller));
    }

    private static async Task StoreAsync(AdminHarness admin, string name, bool withKey = true)
    {
        var values = new Dictionary<string, string> { ["ApiKey"] = "send-" + name };
        if (withKey)
        {
            values["DomainKey"] = "domain-" + name;
        }

        var store = admin.Factory.Services.GetRequiredService<IProviderStore>();
        await store.AddAsync(new ProviderSettings(name, new QuotaPolicy(100, QuotaWindow.Monthly), values, null));
    }

    private static async Task<List<string>> AuditAsync(AdminHarness admin)
    {
        await using var ctx = admin.OpenDatabase();
        return await ctx.AuditEntries.OrderBy(a => a.Id).Select(a => a.Action + " " + a.Target).ToListAsync();
    }

    [Theory]
    [InlineData("/admin/domains")]
    [InlineData(DomainPage)]
    public async Task The_pages_need_a_signed_in_owner(string path)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser(Caller).GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_page_lists_known_domains_and_refuses_a_name_that_is_not_one_domain()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (response, html) = await admin.GetAsync(browser, "/admin/domains");
        var bad = await browser.GetAsync("/admin/domains/domain?name=" + Uri.EscapeDataString("a.test b.test"));
        var (_, refused) = await admin.GetAsync(browser, bad.Headers.Location!.OriginalString);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains($"data-domain=\"{Domain}\"", html);
        Assert.Contains("href=\"/admin/domains\" aria-current", html);
        Assert.Equal(HttpStatusCode.Redirect, bad.StatusCode);
        Assert.Contains("data-field=\"Domain\"", refused);
    }

    [Fact]
    public async Task The_token_is_saved_encrypted_never_shown_audited_and_removable()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, refused) = await admin.SubmitAsync(browser, "/admin/domains", "/admin/domains?handler=Token", new Dictionary<string, string> { ["Token"] = "short" });
        var (_, saved) = await admin.SubmitAsync(browser, "/admin/domains", "/admin/domains?handler=Token", new Dictionary<string, string> { ["Token"] = Token });

        Assert.Contains("data-field=\"Token\"", refused);
        Assert.Contains("data-token=\"set\"", saved);
        Assert.DoesNotContain(Token, saved);
        Assert.Equal(Token, await admin.Factory.Services.GetRequiredService<IDnsSettings>().GetTokenAsync());
        await using (var ctx = admin.OpenDatabase())
        {
            Assert.DoesNotContain(Token, (await ctx.Settings.SingleAsync(s => s.Name == SqlDnsSettings.TokenSetting)).Value);
        }

        var (_, removed) = await admin.SubmitAsync(browser, "/admin/domains", "/admin/domains?handler=RemoveToken", new Dictionary<string, string>());

        Assert.Contains("data-token=\"missing\"", removed);
        Assert.Equal(["dns.token.set cloudflare", "dns.token.removed cloudflare"], (await AuditAsync(admin)).Where(a => a.StartsWith("dns.", StringComparison.Ordinal)));
        Assert.DoesNotContain(admin.Factory.Logs.Lines, l => l.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_form_without_its_antiforgery_token_is_refused()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var (_, page) = await admin.GetAsync(browser, "/admin/domains");

        var (response, _) = await admin.PostAsync(browser, "/admin/domains?handler=Token", new Dictionary<string, string> { ["Token"] = Token }, page, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await admin.Factory.Services.GetRequiredService<IDnsSettings>().GetTokenAsync());
    }

    [Fact]
    public async Task Each_provider_shows_how_it_can_set_up_the_domain()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        await StoreAsync(admin, "alpha");
        await StoreAsync(admin, "beta", withKey: false);

        var (_, html) = await admin.GetAsync(browser, DomainPage);

        Assert.Contains("data-provider=\"alpha\" data-support=\"Automatic\" data-state=\"NotAdded\"", html);
        Assert.Contains("data-provider=\"beta\" data-support=\"NoKey\"", html);
        Assert.Contains("data-provider=\"test\" data-support=\"Dashboard\"", html);
        Assert.Contains("No Cloudflare token", html);
    }

    [Fact]
    public async Task From_adding_to_applying_to_verifying_the_owner_sets_up_a_domain()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        await StoreAsync(admin, "alpha");
        admin.Factory.DnsZones.Hold("example.test", "TXT", "mail.example.test", "\"v=spf1 include:_spf.ionos.test ~all\"");
        await admin.Factory.Services.GetRequiredService<IDnsSettings>().SetTokenAsync(Token);

        var (_, page) = await admin.GetAsync(browser, DomainPage);
        Assert.Contains("name=\"Providers\" value=\"alpha\" form=\"add-form\"", page);
        var (_, none) = await admin.SubmitAsync(browser, DomainPage, DomainPage + "&handler=Add", new Dictionary<string, string>());
        Assert.Contains("Tick the providers", none);
        var (_, added) = await admin.SubmitAsync(browser, DomainPage, DomainPage + "&handler=Add", new Dictionary<string, string> { ["Providers"] = "alpha" });
        Assert.Contains("data-provider=\"alpha\" data-support=\"Automatic\" data-state=\"Pending\"", added);
        Assert.Contains("data-record=\"TXT alpha._domainkey.mail.example.test\" data-action=\"Add\"", added);
        Assert.Contains("data-record=\"TXT mail.example.test\" data-action=\"Update\"", added);
        Assert.Contains("Apply 2 changes in Cloudflare", added);

        var (_, unconfirmed) = await admin.SubmitAsync(browser, DomainPage, DomainPage + "&handler=Apply", new Dictionary<string, string>());
        Assert.Contains("data-field=\"Dns\"", unconfirmed);
        Assert.Empty(admin.Factory.DnsZones.Added);

        var (_, applied) = await admin.SubmitAsync(browser, DomainPage, DomainPage + "&handler=Apply", new Dictionary<string, string> { ["Confirm"] = "yes" });
        Assert.Equal("alpha._domainkey.mail.example.test", Assert.Single(admin.Factory.DnsZones.Added).Record.Name);
        Assert.Equal("v=spf1 include:_spf.ionos.test include:spf.alpha.test ~all", Assert.Single(admin.Factory.DnsZones.Updated).Record.Value);
        Assert.Contains("data-record=\"TXT alpha._domainkey.mail.example.test\" data-action=\"Present\"", applied);
        Assert.Equal(Token, admin.Factory.DnsZones.Token);

        admin.Factory.DomainAdapters["alpha"].Setup.VerifiesOnCheck = true;
        var (_, verified) = await admin.SubmitAsync(browser, DomainPage, DomainPage + "&handler=Verify", new Dictionary<string, string>());
        Assert.Contains("data-provider=\"alpha\" data-support=\"Automatic\" data-state=\"Verified\"", verified);
        var stored = (await admin.Factory.Services.GetRequiredService<IProviderStore>().ListAsync()).Single(p => p.Name == "alpha");
        Assert.Equal([Domain], stored.Domains);

        Assert.Equal(
            ["domain.added alpha: " + Domain, "dns.record.updated TXT mail.example.test", "dns.record.added TXT alpha._domainkey.mail.example.test", "domain.verified alpha: " + Domain],
            (await AuditAsync(admin)).Where(a => a.StartsWith("domain.", StringComparison.Ordinal) || a.StartsWith("dns.record", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Check_now_stores_the_result_shows_every_finding_and_the_list_shows_the_worst()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        admin.Factory.PublicDns.Txt(Domain, "v=spf1 -all");
        admin.Factory.PublicDns.Txt("_dmarc." + Domain, "v=DMARC1; p=none");

        var (_, before) = await admin.GetAsync(browser, "/admin/domains");
        Assert.Contains("data-health=\"unchecked\"", before);

        var (response, checkedPage) = await admin.SubmitAsync(browser, DomainPage, DomainPage + "&handler=Check", new Dictionary<string, string>());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-finding=\"dmarc-none\" data-severity=\"Info\"", checkedPage);
        Assert.Contains("p=none", checkedPage);
        await using (var ctx = admin.OpenDatabase())
        {
            Assert.Equal(Domain, (await ctx.DomainHealthReports.SingleAsync()).Domain);
        }

        Assert.Contains("domain.checked " + Domain, await AuditAsync(admin));
        var (_, list) = await admin.GetAsync(browser, "/admin/domains");
        Assert.Contains($"data-domain=\"{Domain}\" data-health=\"Info\"", list);

        admin.Factory.PublicDns.Txt("_dmarc." + Domain);
        var (_, again) = await admin.SubmitAsync(browser, DomainPage, DomainPage + "&handler=Check", new Dictionary<string, string>());
        Assert.Contains("data-finding=\"dmarc-missing\" data-severity=\"Warning\"", again);
        var (_, worse) = await admin.GetAsync(browser, "/admin/domains");
        Assert.Contains($"data-domain=\"{Domain}\" data-health=\"Warning\"", worse);
    }

    [Fact]
    public async Task Check_now_needs_the_form_token_and_a_valid_domain()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, page) = await admin.GetAsync(browser, DomainPage);
        var (forged, _) = await admin.PostAsync(browser, DomainPage + "&handler=Check", new Dictionary<string, string>(), page, withToken: false);
        var (bad, _) = await admin.PostAsync(browser, "/admin/domains/domain?name=a%20b&handler=Check", new Dictionary<string, string>(), page);

        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, bad.StatusCode);
        Assert.Empty(admin.Factory.PublicDns.Asked);
        Assert.DoesNotContain(await AuditAsync(admin), a => a.StartsWith("domain.checked", StringComparison.Ordinal));
    }
}
