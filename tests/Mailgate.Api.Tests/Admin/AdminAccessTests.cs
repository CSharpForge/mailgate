using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Mailgate.Api.Tests.Data;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-001, ADM-002, ADM-003, ADM-009, ADM-043, ADM-044, ADM-072, ADM-073 and ADM-079: who can reach the admin interface and what it sends back.</summary>
[Collection(SqlServerCollection.Name)]
public partial class AdminAccessTests(SqlServerFixture sql)
{
    private const string AdminCsp =
        "default-src 'none'; style-src 'self'; img-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    [Theory]
    [InlineData("/admin")]
    [InlineData("/admin/signin")]
    [InlineData("/admin/setup")]
    [InlineData("/admin/home")]
    [InlineData("/admin/admin.css")]
    [InlineData("/admin/favicon.svg")]
    public async Task Switched_off_every_admin_path_answers_like_an_unknown_path(string path)
    {
        using var admin = await AdminHarness.StartAsync(sql, adminEnabled: false);
        var browser = admin.NewBrowser();

        var asked = await browser.GetAsync(path);
        var unknown = await browser.GetAsync("/no-such-path");

        Assert.Equal(HttpStatusCode.NotFound, asked.StatusCode);
        Assert.Equal(unknown.StatusCode, asked.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await asked.Content.ReadAsStringAsync());
        Assert.Equal(unknown.Headers.TryGetValues("Content-Security-Policy", out var a) ? a.Single() : null, asked.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Null(admin.SetupCode);
    }

    [Theory]
    [InlineData("/admin")]
    [InlineData("/admin/signin")]
    [InlineData("/admin/setup")]
    [InlineData("/admin/home")]
    [InlineData("/admin/admin.css")]
    [InlineData("/admin/favicon.svg")]
    public async Task A_caller_outside_the_allowed_networks_is_refused_before_anything_else(string path)
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var outsider = admin.NewBrowser("8.8.8.8");

        var response = await outsider.GetAsync(path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_post_from_outside_the_allowed_networks_is_refused_even_with_a_valid_token()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var insider = admin.NewBrowser();
        var (_, page) = await admin.GetAsync(insider, "/admin/signin");
        var outsider = admin.NewBrowser("8.8.8.8");

        var (response, _) = await admin.PostAsync(outsider, "/admin/signin", new Dictionary<string, string> { ["UserName"] = "x" }, page);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Pages_that_need_a_signed_in_owner_send_a_visitor_to_sign_in_and_reveal_nothing()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        await admin.CompleteSetupAsync();
        var visitor = admin.NewBrowser();

        foreach (var path in new[] { "/admin/home", "/admin/audit" })
        {
            var response = await visitor.GetAsync(path);

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Actions_that_need_a_signed_in_owner_are_refused_with_401_for_a_visitor()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        await admin.CompleteSetupAsync();
        var visitor = admin.NewBrowser();
        var (_, page) = await admin.GetAsync(visitor, "/admin/signin");

        var (response, _) = await admin.PostAsync(visitor, "/admin/signout", new Dictionary<string, string>(), page);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_responses_carry_the_security_headers_and_a_policy_that_allows_no_script()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var signedIn = await admin.SignInAsync(owner);

        foreach (var (browser, path) in new[]
                 {
                     (admin.NewBrowser(), "/admin/signin"), (admin.NewBrowser(), "/admin/admin.css"), (signedIn, "/admin/home"), (signedIn, "/admin/audit"),
                 })
        {
            var response = await browser.GetAsync(path);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(AdminCsp, response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").Single());
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.False(response.Headers.Contains("Server"));
        }
    }

    [Fact]
    public async Task The_style_sheet_is_served_without_signing_in()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var response = await admin.NewBrowser().GetAsync("/admin/admin.css");

        Assert.Equal("text/css", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("body", await response.Content.ReadAsStringAsync());
    }

    // ADM-079
    [Fact]
    public async Task The_mark_is_served_as_a_script_free_svg_without_signing_in()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var response = await admin.NewBrowser().GetAsync("/admin/favicon.svg");
        var svg = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/svg+xml", response.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("<svg", svg.TrimStart());
        Assert.Contains("#0a6b59", svg);
        Assert.DoesNotContain("<script", svg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)\son\w+\s*=", svg);
        Assert.DoesNotMatch(@"(?i)(href|src)\s*=\s*[""']?(https?:)?//", svg);
        Assert.Equal(AdminCsp, response.Headers.GetValues("Content-Security-Policy").Single());
    }

    // ADM-079
    [Fact]
    public async Task Every_page_links_the_mark_as_its_icon_and_shows_it_in_the_brand()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var signedIn = await admin.SignInAsync(owner);

        foreach (var (browser, path) in new[] { (admin.NewBrowser(), "/admin/signin"), (signedIn, "/admin/home"), (signedIn, "/admin/providers") })
        {
            var (_, page) = await admin.GetAsync(browser, path);

            Assert.Contains("<link rel=\"icon\" href=\"/admin/favicon.svg\" type=\"image/svg+xml\" />", page);
            Assert.Matches(@"class=""brand""[^>]*>\s*<img class=""brand-mark"" src=""/admin/favicon.svg"" alt="""" width=""24"" height=""24"" />", page);
        }
    }

    [Fact]
    public async Task No_admin_page_uses_script_or_loads_anything_from_another_host()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var signedIn = await admin.SignInAsync(owner);
        var pages = new List<string>();
        pages.Add((await admin.GetAsync(admin.NewBrowser(), "/admin/signin")).Html);
        pages.Add((await admin.GetAsync(signedIn, "/admin/home")).Html);
        pages.Add((await admin.GetAsync(signedIn, "/admin/audit")).Html);

        // The setup page only exists before an owner does: check it on a second database.
        using var fresh = await AdminHarness.StartAsync(sql);
        pages.Add((await fresh.GetAsync(fresh.NewBrowser(), "/admin/setup")).Html);

        foreach (var html in pages)
        {
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"(?i)\bon[a-z]+\s*=", Regex.Replace(html, "<[^>]*>", m => Regex.Replace(m.Value, "\"[^\"]*\"", "\"\"")));
            Assert.DoesNotMatch(@"(?i)(src|href|action)\s*=\s*""(https?:)?//", html);
        }
    }

    [Theory]
    [InlineData("SessionIdleMinutes")]
    [InlineData("MaxFailedSignIns")]
    [InlineData("LockoutMinutes")]
    [InlineData("MaxFailuresPerAddress")]
    [InlineData("FailureWindowMinutes")]
    public async Task A_number_below_one_in_the_admin_settings_stops_the_start_naming_the_setting(string setting)
    {
        var connection = await sql.CreateDatabaseConnectionStringAsync();
        var factory = new MailgateFactory { UseInMemoryStores = false, AdminEnabled = true };
        factory.ExtraSettings["ConnectionStrings:Default"] = connection;
        factory.ExtraSettings[$"Mailgate:Admin:{setting}"] = "0";
        using var _ = factory;

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains($"Mailgate:Admin:{setting}", error.ToString());
    }

    [Fact]
    public async Task The_admin_pages_have_their_own_request_allowance_per_address_that_the_site_api_does_not_share()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var browser = admin.NewBrowser("10.0.0.60");

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 125; i++)
        {
            statuses.Add((await browser.GetAsync("/admin/admin.css")).StatusCode);
        }

        Assert.Equal(120, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        var apiRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/emails/00000000-0000-0000-0000-000000000000");
        apiRequest.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
        apiRequest.Headers.Add("X-Test-Remote-IP", "10.0.0.60");
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(apiRequest)).StatusCode);
    }

    [Theory]
    [InlineData("/admin")]
    [InlineData("/admin/signin")]
    [InlineData("/admin/setup")]
    [InlineData("/admin/admin.css")]
    public async Task Over_plain_http_from_a_public_address_the_admin_interface_is_refused_with_an_empty_403_and_a_log_line(string path)
    {
        // The network check would refuse a public address anyway, so this one is let in to reach the HTTPS rule.
        using var admin = await AdminHarness.StartAsync(sql, settings: new() { ["Mailgate:Access:AllowedNetworks"] = "203.0.113.0/24" });
        var browser = admin.NewBrowser("203.0.113.7", https: false);

        var response = await browser.GetAsync(path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Contains(admin.Factory.Logs.Lines, l => l.Contains("plain HTTP only to private networks") && l.Contains("203.0.113.7"));
    }

    [Theory]
    [InlineData("192.168.0.20")]
    [InlineData("10.1.2.3")]
    [InlineData("172.19.0.1")]
    public async Task Over_plain_http_from_a_private_network_the_pages_are_served_and_a_form_works(string address)
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var browser = admin.NewBrowser(address, https: false);

        var page = await browser.GetAsync("/admin/setup");
        var html = await page.Content.ReadAsStringAsync();
        var posted = await admin.PostAsync(browser, "/admin/setup", new Dictionary<string, string>
        {
            ["SetupCode"] = admin.SetupCode!,
            ["UserName"] = "owner",
            ["Password"] = AdminHarness.Password,
            ["ConfirmPassword"] = AdminHarness.Password,
        }, html);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(HttpStatusCode.OK, posted.Response.StatusCode);
        await using var ctx = admin.OpenDatabase();
        Assert.Single(ctx.Users);
    }

    [Fact]
    public async Task Plain_http_from_a_private_network_can_be_switched_off()
    {
        using var admin = await AdminHarness.StartAsync(sql, settings: new() { ["Mailgate:Admin:AllowPlainHttpOnPrivateNetworks"] = "false" });

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.NewBrowser("192.168.0.20", https: false).GetAsync("/admin/signin")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.NewBrowser("127.0.0.1", https: false).GetAsync("/admin/signin")).StatusCode);
    }

    [Fact]
    public async Task The_admin_interface_is_on_when_nothing_says_otherwise()
    {
        var factory = new MailgateFactory { UseInMemoryStores = false, AdminEnabled = true, LeaveAdminSettingUnset = true };
        factory.ExtraSettings["ConnectionStrings:Default"] = await sql.CreateDatabaseConnectionStringAsync();
        using (factory)
        {
            var response = await factory.CreateClient().GetAsync("/admin/signin");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task Plain_http_is_allowed_from_the_machine_itself_so_development_works_and_nothing_crashes()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var local = admin.NewBrowser(https: false);
        var loopback = admin.NewBrowser("127.0.0.1", https: false);

        foreach (var browser in new[] { local, loopback })
        {
            var signIn = await browser.GetAsync("/admin/signin");
            var setup = await browser.GetAsync("/admin/setup");

            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
            Assert.Contains("__RequestVerificationToken", await signIn.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Behind_the_trusted_proxy_that_says_it_spoke_https_the_pages_are_served()
    {
        using var admin = await AdminHarness.StartAsync(sql, settings: new() { ["Mailgate:Access:TrustedProxies"] = "10.0.0.9" });
        var browser = admin.NewBrowser("10.0.0.9", https: false);
        browser.DefaultRequestHeaders.Add("X-Forwarded-For", "192.168.0.5");
        browser.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");

        var response = await browser.GetAsync("/admin/signin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.Contains("antiforgery", StringComparison.OrdinalIgnoreCase) && c.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Behind_the_trusted_proxy_that_says_it_spoke_plain_http_the_pages_are_refused_when_plain_http_is_switched_off()
    {
        using var admin = await AdminHarness.StartAsync(sql, settings: new()
        {
            ["Mailgate:Access:TrustedProxies"] = "10.0.0.9",
            ["Mailgate:Admin:AllowPlainHttpOnPrivateNetworks"] = "false",
        });
        var browser = admin.NewBrowser("10.0.0.9", https: false);
        browser.DefaultRequestHeaders.Add("X-Forwarded-For", "192.168.0.5");
        browser.DefaultRequestHeaders.Add("X-Forwarded-Proto", "http");

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/admin/signin")).StatusCode);
    }

    [Fact]
    public async Task Turning_the_admin_interface_on_changes_nothing_for_the_site_api_the_health_check_or_webhooks()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var client = admin.NewBrowser();

        var health = await client.GetAsync("/healthz");
        var noKey = await client.PostAsJsonAsync("/v1/emails", new { to = "user@example.test", subject = "Hi", textBody = "Hi" });
        var webhook = await client.PostAsync("/webhooks/unknown", new StringContent("{}"));

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails") { Content = JsonContent.Create(new { to = "user@example.test", subject = "Hi", textBody = "Hi" }) };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
        var accepted = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, webhook.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", accepted.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task The_bare_address_opens_the_admin_interface()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser("192.168.0.20", https: false).GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_bare_address_is_still_behind_the_network_check_and_unknown_with_the_admin_interface_off()
    {
        using var on = await AdminHarness.StartAsync(sql);
        using var off = await AdminHarness.StartAsync(sql, adminEnabled: false);

        Assert.Equal(HttpStatusCode.Forbidden, (await on.NewBrowser("203.0.113.7").GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await off.NewBrowser().GetAsync("/")).StatusCode);
    }
}
