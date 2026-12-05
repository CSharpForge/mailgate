using Mailgate.Api.Tests.Data;
using System.Net;
using Mailgate.Infrastructure.Data;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-023: the providers page.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminProvidersTests(SqlServerFixture sql)
{
    private static readonly Dictionary<string, string> TwoProviders = new()
    {
        ["Mailgate:Rotation:Providers:0:Name"] = "test",
        ["Mailgate:Rotation:Providers:0:Limit"] = "300",
        ["Mailgate:Rotation:Providers:0:Window"] = "Daily",
        ["Mailgate:Rotation:Providers:1:Name"] = "beta",
        ["Mailgate:Rotation:Providers:1:Limit"] = "6000",
        ["Mailgate:Rotation:Providers:1:Window"] = "Monthly",
    };

    private async Task<(AdminHarness Admin, HttpClient Browser)> StartAsync()
    {
        var admin = await AdminHarness.StartAsync(sql, settings: TwoProviders, extraProviders: ["beta"]);
        var owner = await admin.CompleteSetupAsync();
        return (admin, await admin.SignInAsync(owner, "10.0.0.5"));
    }

    [Fact]
    public async Task The_page_needs_a_signed_in_owner()
    {
        using var admin = await AdminHarness.StartAsync(sql, settings: TwoProviders, extraProviders: ["beta"]);

        var response = await admin.NewBrowser("10.0.0.5").GetAsync("/admin/providers");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Shows_each_provider_in_priority_order_with_its_limit_window_and_use()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var now = DateTimeOffset.UtcNow;
        var dayStart = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
        await using (var ctx = admin.OpenDatabase())
        {
            ctx.ProviderUsage.Add(new ProviderUsage { Provider = "test", WindowStart = dayStart, Used = 42 });
            await ctx.SaveChangesAsync();
        }

        var (response, html) = await admin.GetAsync(browser, "/admin/providers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(html.IndexOf("data-provider=\"test\"", StringComparison.Ordinal) < html.IndexOf("data-provider=\"beta\"", StringComparison.Ordinal));
        Assert.Contains("<td data-column=\"used\">42</td>", html);
        Assert.Contains("<td data-column=\"limit\">300</td>", html);
        Assert.Contains("<td data-column=\"limit\">6000</td>", html);
        Assert.Contains("Daily", html);
        Assert.Contains("Monthly", html);
        Assert.Contains(dayStart.AddDays(1).ToString("yyyy-MM-dd HH:mm"), html);
        Assert.Contains("<td data-column=\"used\">0</td>", html);
    }

    [Fact]
    public async Task Says_when_a_provider_is_marked_exhausted_and_until_when()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var until = DateTimeOffset.UtcNow.AddHours(3);
        await using (var ctx = admin.OpenDatabase())
        {
            ctx.ProviderExhaustions.Add(new ProviderExhaustion { Provider = "beta", Until = until });
            await ctx.SaveChangesAsync();
        }

        var (_, html) = await admin.GetAsync(browser, "/admin/providers");

        Assert.Contains("data-state=\"exhausted\"", html);
        Assert.Contains(until.ToString("yyyy-MM-dd HH:mm"), html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "data-state=\"exhausted\""));
    }

    [Fact]
    public async Task The_page_is_read_only_and_a_request_to_view_it_changes_nothing()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/providers");
        var post = await admin.PostAsync(browser, "/admin/providers", new Dictionary<string, string>(), html);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.Response.StatusCode);
        await using var ctx = admin.OpenDatabase();
        Assert.Empty(ctx.ProviderUsage);
        Assert.Empty(ctx.ProviderExhaustions);
    }
}
