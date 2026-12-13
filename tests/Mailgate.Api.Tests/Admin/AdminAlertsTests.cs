using System.Net;
using Mailgate.Api.Tests.Data;
using Mailgate.Core.Alerts;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ALR-010: the Overview page shows whether Discord alerts are on and posts a test alert.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminAlertsTests(SqlServerFixture sql)
{
    private const string Caller = "10.0.0.5";

    [Fact]
    public async Task Without_a_webhook_the_overview_says_alerts_are_off_and_offers_no_test()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var browser = await admin.SignInAsync(await admin.CompleteSetupAsync(), Caller);

        var (_, html) = await admin.GetAsync(browser, "/admin/home");

        Assert.Contains("data-alerts=\"off\"", html);
        Assert.DoesNotContain("handler=TestAlert", html);
        Assert.Contains("ALERTS_DISCORD_WEBHOOK_URL", html);
    }

    [Fact]
    public async Task With_alerts_on_the_owner_can_send_a_test_alert_which_is_audited()
    {
        var alerts = new RecordingAlertSink();
        using var admin = await AdminHarness.StartAsync(sql, alerts: alerts);
        var browser = await admin.SignInAsync(await admin.CompleteSetupAsync(), Caller);

        var (_, page) = await admin.GetAsync(browser, "/admin/home");
        Assert.Contains("data-alerts=\"on\"", page);

        var (refused, _) = await admin.PostAsync(browser, "/admin/home?handler=TestAlert", new Dictionary<string, string>(), page, withToken: false);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.DoesNotContain(alerts.Alerts, a => a.Kind == AlertKind.Test);

        var (response, html) = await admin.PostAsync(browser, "/admin/home?handler=TestAlert", new Dictionary<string, string>(), page);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("A test alert is on its way to Discord.", html);
        Assert.Single(alerts.Alerts, a => a.Kind == AlertKind.Test);
        await using var ctx = admin.OpenDatabase();
        Assert.Contains(await ctx.AuditEntries.Select(a => a.Action + " " + a.Target).ToListAsync(), a => a == "alerts.tested discord");
    }
}
