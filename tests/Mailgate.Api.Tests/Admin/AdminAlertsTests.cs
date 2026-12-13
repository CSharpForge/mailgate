using System.Net;
using Mailgate.Api.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ALR-010 to ALR-014: the Alerts pages, through the real pipeline, a real database and a fake channel type.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminAlertsTests(SqlServerFixture sql)
{
    private const string Caller = "10.0.0.5";
    private const string Url = "https://discord.test/api/webhooks/1/not-a-real-webhook-token";

    private async Task<(AdminHarness Admin, HttpClient Browser)> StartAsync()
    {
        var admin = await AdminHarness.StartAsync(sql);
        return (admin, await admin.SignInAsync(await admin.CompleteSetupAsync(), Caller));
    }

    private static Dictionary<string, string> Channel(string name = "Ops", string target = Url) =>
        new() { ["Type"] = "discord", ["Name"] = name, ["Target"] = target };

    private static async Task<List<string>> AuditAsync(AdminHarness admin)
    {
        await using var ctx = admin.OpenDatabase();
        return await ctx.AuditEntries.OrderBy(a => a.Id).Select(a => a.Action + " " + a.Target).ToListAsync();
    }

    [Theory]
    [InlineData("/admin/alerts")]
    [InlineData("/admin/alerts/edit?id=1")]
    public async Task The_pages_need_a_signed_in_owner(string path)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser(Caller).GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_navigation_and_the_overview_lead_to_alerts_and_an_empty_page_says_nothing_is_posted()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, home) = await admin.GetAsync(browser, "/admin/home");
        var (_, page) = await admin.GetAsync(browser, "/admin/alerts");

        Assert.Contains("<a href=\"/admin/alerts\"", home);
        Assert.Contains("href=\"/admin/alerts\" aria-current", page);
        Assert.Contains("<strong>Alerts</strong>", home);
        Assert.Contains("data-warning=\"no-channel\"", page);
    }

    [Fact]
    public async Task The_owner_adds_tests_edits_and_removes_a_channel_and_the_target_is_never_shown()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, refused) = await admin.SubmitAsync(browser, "/admin/alerts", "/admin/alerts?handler=Add", Channel(target: "ftp://nope-target"));
        Assert.Contains("data-field=\"Target\"", refused);
        Assert.DoesNotContain("nope-target", refused);

        var (_, added) = await admin.SubmitAsync(browser, "/admin/alerts", "/admin/alerts?handler=Add", Channel());
        Assert.Contains("data-channel=\"Ops\" data-state=\"on\"", added);
        Assert.DoesNotContain("not-a-real-webhook-token", added);
        int id;
        await using (var ctx = admin.OpenDatabase())
        {
            var row = await ctx.AlertChannels.SingleAsync();
            id = row.Id;
            Assert.DoesNotContain("not-a-real-webhook-token", row.Target);
        }

        var (_, tested) = await admin.SubmitAsync(browser, "/admin/alerts", "/admin/alerts?handler=Test", new Dictionary<string, string> { ["Id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Assert.Contains("A test alert was posted to Ops.", tested);
        var post = Assert.Single(admin.Factory.AlertTypes.Posts);
        Assert.Equal(Url, post.Target);

        var edit = $"/admin/alerts/edit?id={id}";
        var (_, editPage) = await admin.GetAsync(browser, edit);
        Assert.DoesNotContain("not-a-real-webhook-token", editPage);
        var (saved, _) = await admin.SubmitAsync(browser, edit, edit, new Dictionary<string, string> { ["Name"] = "Ops room", ["Target"] = "" });
        Assert.Equal("/admin/alerts?saved=updated", saved.Headers.Location?.OriginalString);
        var (_, list) = await admin.GetAsync(browser, "/admin/alerts?saved=updated");
        Assert.Contains("data-channel=\"Ops room\" data-state=\"off\"", list);

        var (notConfirmed, _) = await admin.SubmitAsync(browser, edit, edit + "&handler=Remove", new Dictionary<string, string>());
        Assert.Equal(HttpStatusCode.OK, notConfirmed.StatusCode);
        var (removed, _) = await admin.SubmitAsync(browser, edit, edit + "&handler=Remove", new Dictionary<string, string> { ["Confirm"] = "yes" });
        Assert.Equal("/admin/alerts?saved=removed", removed.Headers.Location?.OriginalString);

        Assert.Equal(
            ["alerts.channel.added Ops", "alerts.tested Ops", "alerts.channel.updated Ops room", "alerts.channel.removed Ops room"],
            (await AuditAsync(admin)).Where(a => a.StartsWith("alerts.", StringComparison.Ordinal)));
        Assert.DoesNotContain(admin.Factory.Logs.Lines, l => l.Contains("not-a-real-webhook-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_form_without_its_antiforgery_token_is_refused()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var (_, page) = await admin.GetAsync(browser, "/admin/alerts");

        var (response, _) = await admin.PostAsync(browser, "/admin/alerts?handler=Add", Channel(), page, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var ctx = admin.OpenDatabase();
        Assert.Empty(await ctx.AlertChannels.ToListAsync());
    }
}
