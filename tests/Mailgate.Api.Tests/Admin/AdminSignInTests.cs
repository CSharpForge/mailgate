using System.Net;
using System.Text.RegularExpressions;
using Mailgate.Api.Tests.Data;
using Mailgate.Core.Admin;
using Mailgate.Infrastructure.Audit;
using Mailgate.TestSupport;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-003 to ADM-008, ADM-041, ADM-071: signing in with a name and password, and the session after it.</summary>
[Collection(SqlServerCollection.Name)]
public partial class AdminSignInTests(SqlServerFixture sql)
{
    private static Dictionary<string, string> Fields(string user, string password) =>
        new() { ["UserName"] = user, ["Password"] = password };

    private static Task<(HttpResponseMessage Response, string Html)> SignInAsync(AdminHarness admin, HttpClient browser, string user, string password) =>
        admin.SubmitAsync(browser, "/admin/signin", "/admin/signin", Fields(user, password));

    private static string WithoutTokens(string html) => TokenValue().Replace(html, "value=\"\"");

    [GeneratedRegex("value=\"CfDJ[^\"]*\"")]
    private static partial Regex TokenValue();

    private static IReadOnlyList<AuditEntry> Audit(AdminHarness admin) =>
        new SqlAuditLog(new TestDbFactory(admin)).ListAsync(0, 100).GetAwaiter().GetResult();

    [Fact]
    public async Task The_right_name_and_password_open_the_interface()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync("the-owner");
        var browser = admin.NewBrowser();

        var (response, _) = await SignInAsync(admin, browser, owner.UserName, owner.Password);
        var home = await admin.GetAsync(browser, "/admin/home");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/home", response.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, home.Response.StatusCode);
        Assert.Contains("the-owner", home.Html);
    }

    [Fact]
    public async Task The_session_cookie_is_http_only_secure_same_site_strict_and_limited_to_the_admin_path()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var browser = admin.NewBrowser();

        var (response, _) = await SignInAsync(admin, browser, owner.UserName, owner.Password);

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("mailgate.admin=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/admin", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", cookie, StringComparison.OrdinalIgnoreCase); // a session cookie, not kept after the browser closes
    }

    [Fact]
    public async Task A_wrong_name_or_password_get_exactly_the_same_answer()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();

        var wrongName = await SignInAsync(admin, admin.NewBrowser(), "someone-else", owner.Password);
        var wrongPassword = await SignInAsync(admin, admin.NewBrowser(), owner.UserName, "not the password at all");
        var noPassword = await SignInAsync(admin, admin.NewBrowser(), owner.UserName, "");

        foreach (var attempt in new[] { wrongPassword, noPassword })
        {
            Assert.Equal(wrongName.Response.StatusCode, attempt.Response.StatusCode);
            Assert.Equal(WithoutTokens(wrongName.Html), WithoutTokens(attempt.Html));
        }

        Assert.Equal(HttpStatusCode.OK, wrongName.Response.StatusCode);
        Assert.Contains("Sign-in failed", wrongName.Html);
        Assert.DoesNotContain(wrongName.Response.Headers, h => h.Key == "Set-Cookie" && h.Value.Any(v => v.StartsWith("mailgate.admin=", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_sign_in_page_asks_only_for_the_name_the_password_and_whether_to_stay_signed_in()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        await admin.CompleteSetupAsync();

        var (_, html) = await admin.GetAsync(admin.NewBrowser(), "/admin/signin");

        var fields = Regex.Matches(html, "<input[^>]*name=\"([^\"]+)\"").Select(m => m.Groups[1].Value).Where(n => n != "__RequestVerificationToken").ToList();
        Assert.Equal(["UserName", "Password", "KeepSignedIn"], fields);
        Assert.DoesNotContain("authenticator", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Too_many_failures_lock_the_account_so_even_the_right_details_are_refused_the_same_way()
    {
        using var admin = await AdminHarness.StartAsync(sql, settings: new() { ["Mailgate:Admin:MaxFailedSignIns"] = "3", ["Mailgate:Admin:MaxFailuresPerAddress"] = "50" });
        var owner = await admin.CompleteSetupAsync();
        for (var i = 0; i < 3; i++)
        {
            await SignInAsync(admin, admin.NewBrowser(), owner.UserName, "wrong password number " + i);
        }

        var locked = await SignInAsync(admin, admin.NewBrowser(), owner.UserName, owner.Password);

        Assert.Equal(HttpStatusCode.OK, locked.Response.StatusCode);
        Assert.Contains("Sign-in failed", locked.Html);
    }

    [Fact]
    public async Task Too_many_failures_from_one_address_block_that_address_but_not_another()
    {
        using var admin = await AdminHarness.StartAsync(sql, settings: new() { ["Mailgate:Admin:MaxFailuresPerAddress"] = "3", ["Mailgate:Admin:MaxFailedSignIns"] = "50" });
        var owner = await admin.CompleteSetupAsync();
        var attacker = admin.NewBrowser("10.0.0.50");
        for (var i = 0; i < 3; i++)
        {
            await SignInAsync(admin, attacker, "nobody", "nothing at all " + i);
        }

        var blocked = await SignInAsync(admin, attacker, owner.UserName, owner.Password);
        var elsewhere = await SignInAsync(admin, admin.NewBrowser("10.0.0.51"), owner.UserName, owner.Password);

        Assert.Equal(HttpStatusCode.OK, blocked.Response.StatusCode);
        Assert.Contains("Sign-in failed", blocked.Html);
        Assert.Equal(HttpStatusCode.Redirect, elsewhere.Response.StatusCode);
    }

    [Fact]
    public async Task The_address_block_ends_after_the_window()
    {
        var clock = new FakeTime(DateTimeOffset.UtcNow);
        using var admin = await AdminHarness.StartAsync(sql, clock: clock, settings: new() { ["Mailgate:Admin:MaxFailuresPerAddress"] = "2", ["Mailgate:Admin:FailureWindowMinutes"] = "15", ["Mailgate:Admin:MaxFailedSignIns"] = "50" });
        var owner = await admin.CompleteSetupAsync();
        var browser = admin.NewBrowser("10.0.0.50");
        await SignInAsync(admin, browser, "nobody", "nothing at all 1");
        await SignInAsync(admin, browser, "nobody", "nothing at all 2");
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(admin, browser, owner.UserName, owner.Password)).Response.StatusCode);

        clock.Set(clock.GetUtcNow().AddMinutes(16));

        Assert.Equal(HttpStatusCode.Redirect, (await SignInAsync(admin, browser, owner.UserName, owner.Password)).Response.StatusCode);
    }

    [Fact]
    public async Task Failed_sign_ins_are_logged_and_audited_without_the_name_or_password_that_was_typed()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        const string typedName = "typed-name-xyz";
        const string typedPassword = "typed password 12345 abc";

        await SignInAsync(admin, admin.NewBrowser("10.0.0.77"), typedName, typedPassword);

        var entries = Audit(admin);
        var failed = Assert.Single(entries, e => e.Action == "signin.failed");
        Assert.Equal("10.0.0.77", failed.Address);
        Assert.Null(failed.Target);
        var everything = string.Join('\n', admin.Factory.Logs.Lines) + string.Join('\n', entries.Select(e => $"{e.Action} {e.Target} {e.Address}"));
        Assert.DoesNotContain(typedName, everything);
        Assert.DoesNotContain(typedPassword, everything);
        Assert.DoesNotContain(owner.Password, everything);
        Assert.Contains(admin.Factory.Logs.Lines, l => l.Contains("10.0.0.77") && l.Contains("sign-in", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Sign_in_and_sign_out_are_audited_with_the_address()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync("the-owner");
        var browser = await admin.SignInAsync(owner, "10.0.0.5");
        var (_, home) = await admin.GetAsync(browser, "/admin/home");
        await admin.PostAsync(browser, "/admin/signout", new Dictionary<string, string>(), home);

        var entries = Audit(admin);

        var signedIn = Assert.Single(entries, e => e.Action == "signin.succeeded");
        Assert.Equal(("the-owner", "10.0.0.5"), (signedIn.Target, signedIn.Address));
        var signedOut = Assert.Single(entries, e => e.Action == "signout");
        Assert.Equal(("the-owner", "10.0.0.5"), (signedOut.Target, signedOut.Address));
    }

    [Fact]
    public async Task Signing_out_ends_the_session_even_for_a_copy_of_the_cookie()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var browser = admin.NewBrowser();
        var signIn = await SignInAsync(admin, browser, owner.UserName, owner.Password);
        var cookie = signIn.Response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mailgate.admin=", StringComparison.Ordinal)).Split(';')[0];
        var (_, home) = await admin.GetAsync(browser, "/admin/home");

        var signOut = await admin.PostAsync(browser, "/admin/signout", new Dictionary<string, string>(), home);

        Assert.Equal(HttpStatusCode.Redirect, signOut.Response.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin/home")).StatusCode);
        var thief = admin.NewBrowser();
        var replay = new HttpRequestMessage(HttpMethod.Get, "/admin/home");
        replay.Headers.Add("Cookie", cookie);
        var replayed = await thief.SendAsync(replay);
        Assert.Equal(HttpStatusCode.Redirect, replayed.StatusCode);
        Assert.Equal("/admin/signin", replayed.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task A_session_ends_after_it_has_been_idle_for_the_configured_time_and_stays_alive_while_used()
    {
        var clock = new FakeTime(DateTimeOffset.UtcNow);
        using var admin = await AdminHarness.StartAsync(sql, clock: clock, settings: new() { ["Mailgate:Admin:SessionIdleMinutes"] = "20" });
        var owner = await admin.CompleteSetupAsync();
        var browser = await admin.SignInAsync(owner);

        clock.Set(clock.GetUtcNow().AddMinutes(15));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/admin/home")).StatusCode);

        clock.Set(clock.GetUtcNow().AddMinutes(15)); // 30 minutes after sign-in, 15 after the last request
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/admin/home")).StatusCode);

        clock.Set(clock.GetUtcNow().AddMinutes(21));
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin/home")).StatusCode);
    }

    [Fact]
    public async Task A_form_post_without_a_valid_antiforgery_token_is_refused()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var browser = admin.NewBrowser();
        var (_, page) = await admin.GetAsync(browser, "/admin/signin");
        var fields = Fields(owner.UserName, owner.Password);

        var noToken = await admin.PostAsync(browser, "/admin/signin", fields, page, withToken: false);
        var badToken = await browser.PostAsync("/admin/signin", new FormUrlEncodedContent(new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = "not-a-token" }));

        Assert.Equal(HttpStatusCode.BadRequest, noToken.Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badToken.StatusCode);
        Assert.DoesNotContain(Audit(admin), e => e.Action == "signin.succeeded");
    }

    [Fact]
    public async Task The_antiforgery_cookie_is_http_only_secure_and_same_site_strict()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser().GetAsync("/admin/signin");

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.Contains("antiforgery", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_audit_page_lists_the_entries_newest_first_and_has_no_way_to_change_them()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync("the-owner");
        var browser = await admin.SignInAsync(owner, "10.0.0.5");

        var (response, html) = await admin.GetAsync(browser, "/admin/audit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(html.IndexOf("signin.succeeded", StringComparison.Ordinal) < html.IndexOf("owner.created", StringComparison.Ordinal));
        Assert.Contains("10.0.0.5", html);
        // The only form on the page is the layout's sign-out button: nothing edits or deletes an entry.
        Assert.Single(Regex.Matches(html, "<form", RegexOptions.IgnoreCase));
        Assert.Contains("action=\"/admin/signout\"", html);
        Assert.DoesNotContain("delete", html, StringComparison.OrdinalIgnoreCase);
    }

    // ADM-007: "Keep me signed in" makes the cookie persistent for RememberDays.
    [Fact]
    public async Task Keep_me_signed_in_gives_a_cookie_that_lasts_thirty_days()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var fields = Fields(owner.UserName, owner.Password);
        fields["KeepSignedIn"] = "yes";

        var (response, _) = await admin.SubmitAsync(admin.NewBrowser(), "/admin/signin", "/admin/signin", fields);

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("mailgate.admin=", StringComparison.Ordinal));
        var expires = Regex.Match(cookie, "expires=([^;]+)", RegexOptions.IgnoreCase);
        Assert.True(expires.Success, cookie);
        var at = DateTimeOffset.Parse(expires.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(at, DateTimeOffset.UtcNow.AddDays(29), DateTimeOffset.UtcNow.AddDays(31));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    // ADM-074: the keys behind the cookie are stored, so a restart (a new application over the same database) keeps the owner signed in.
    [Fact]
    public async Task A_session_survives_a_restart_of_mailgate()
    {
        string connectionString;
        string cookie;
        using (var first = await AdminHarness.StartAsync(sql))
        {
            connectionString = first.ConnectionString;
            var owner = await first.CompleteSetupAsync();
            var fields = Fields(owner.UserName, owner.Password);
            fields["KeepSignedIn"] = "yes";
            var (response, _) = await first.SubmitAsync(first.NewBrowser(), "/admin/signin", "/admin/signin", fields);
            cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mailgate.admin=", StringComparison.Ordinal)).Split(';')[0];
        }

        using var second = await AdminHarness.StartAsync(sql, connectionString: connectionString);
        var browser = second.NewBrowser();
        browser.DefaultRequestHeaders.Add("Cookie", cookie);

        var home = await browser.GetAsync("/admin/home");

        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
    }
}
