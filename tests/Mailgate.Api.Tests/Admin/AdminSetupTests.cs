using System.Net;
using System.Text.RegularExpressions;
using Mailgate.Api.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-004, ADM-005, ADM-050 to ADM-057: creating the one owner account on the first-run setup page (one step, no second factor).</summary>
[Collection(SqlServerCollection.Name)]
public partial class AdminSetupTests(SqlServerFixture sql)
{
    private static Dictionary<string, string> Fields(string code, string user = "owner", string password = AdminHarness.Password, string? confirm = null) => new()
    {
        ["SetupCode"] = code,
        ["UserName"] = user,
        ["Password"] = password,
        ["ConfirmPassword"] = confirm ?? password,
    };

    private static Task<(HttpResponseMessage Response, string Html)> SetupAsync(AdminHarness admin, HttpClient browser, Dictionary<string, string> fields) =>
        admin.SubmitAsync(browser, "/admin/setup", "/admin/setup", fields);

    private static async Task<int> UserCountAsync(AdminHarness admin)
    {
        await using var db = admin.OpenDatabase();
        return await db.Users.CountAsync();
    }

    [GeneratedRegex("<input[^>]*name=\"([^\"]+)\"")]
    private static partial Regex InputName();

    [Fact]
    public async Task With_the_interface_on_and_no_owner_a_one_time_code_is_written_to_the_log_once()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var code = Assert.IsType<string>(admin.SetupCode);
        Assert.Equal(1, admin.Factory.Logs.Lines.Count(l => l.Contains(code)));
        Assert.Equal(39, code.Length); // 8 groups of 4 and 7 dashes: 160 bits
    }

    [Fact]
    public async Task A_restart_before_setup_is_finished_gives_a_new_code_and_the_old_one_stops_working()
    {
        var connection = await sql.CreateDatabaseConnectionStringAsync();
        string oldCode;
        using (var first = await AdminHarness.StartAsync(sql, connection))
        {
            oldCode = first.SetupCode!;
        }

        using var second = await AdminHarness.StartAsync(sql, connection);
        var result = await SetupAsync(second, second.NewBrowser(), Fields(oldCode));

        Assert.NotEqual(oldCode, second.SetupCode);
        Assert.Equal(HttpStatusCode.OK, result.Response.StatusCode);
        Assert.Contains("setup code", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await UserCountAsync(second));
    }

    [Fact]
    public async Task Setup_creates_one_owner_with_a_hashed_password_who_can_sign_in_at_once()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var owner = await admin.CompleteSetupAsync("the-owner");

        await using var db = admin.OpenDatabase();
        var user = await db.Users.SingleAsync();
        Assert.Equal("the-owner", user.UserName);
        Assert.NotNull(user.PasswordHash);
        Assert.DoesNotContain(AdminHarness.Password, user.PasswordHash);
        Assert.False(user.TwoFactorEnabled);
        Assert.Empty(await db.UserTokens.ToListAsync()); // no authenticator key, no recovery codes
        await admin.SignInAsync(owner);
    }

    [Fact]
    public async Task Setup_asks_for_the_code_a_name_and_the_password_and_shows_no_authenticator_key_or_recovery_codes()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var browser = admin.NewBrowser();

        var (_, page) = await admin.GetAsync(browser, "/admin/setup");
        var (response, done) = await SetupAsync(admin, browser, Fields(admin.SetupCode!));

        var fields = InputName().Matches(page).Select(m => m.Groups[1].Value).Where(n => n != "__RequestVerificationToken").ToList();
        Assert.Equal(["SetupCode", "UserName", "Password", "ConfirmPassword"], fields);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/admin/signin", done);
        foreach (var html in new[] { page, done })
        {
            Assert.DoesNotContain("authenticator", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("recovery", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            // The mark (ADM-079) is the only image: anything else could be an authenticator QR code.
            var withoutMark = html.Replace("<img class=\"brand-mark\" src=\"/admin/favicon.svg\"", "", StringComparison.Ordinal);
            Assert.DoesNotContain("<img", withoutMark, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("/admin/setup")]
    [InlineData("/admin/setup?handler=Begin")]
    [InlineData("/admin/setup?handler=Complete")]
    [InlineData("/admin/setup?handler=Anything")]
    public async Task Once_an_owner_exists_the_setup_page_and_any_action_on_it_answer_like_an_unknown_path_and_the_code_is_dead(string path)
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var code = admin.SetupCode!;
        await admin.CompleteSetupAsync();
        var browser = admin.NewBrowser();
        var (_, page) = await admin.GetAsync(browser, "/admin/signin");

        var get = await browser.GetAsync(path);
        var post = await admin.PostAsync(browser, path, Fields(code, "second-owner"), page);

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.Response.StatusCode);
        Assert.Equal(1, await UserCountAsync(admin));
        Assert.Equal(1, admin.Factory.Logs.Lines.Count(l => l.Contains(code)));
    }

    [Fact]
    public async Task A_wrong_setup_code_is_refused_creates_nothing_and_is_logged_without_the_typed_code()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        const string typed = "WRNG-CODE-WRNG-CODE-WRNG-CODE-WRNG-CODE";

        var (response, _) = await SetupAsync(admin, admin.NewBrowser(), Fields(typed));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, await UserCountAsync(admin));
        Assert.DoesNotContain(admin.Factory.Logs.Lines, l => l.Contains(typed) || l.Contains(AdminHarness.Password));
        Assert.Contains(admin.Factory.Logs.Lines, l => l.Contains("setup code", StringComparison.OrdinalIgnoreCase) && l.Contains("refused", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(await new Mailgate.Infrastructure.Audit.SqlAuditLog(new TestDbFactory(admin)).ListAsync(0, 10), e => e.Action == "setup.failed");
    }

    [Fact]
    public async Task Wrong_setup_codes_are_limited_per_address_so_even_the_right_code_is_then_refused()
    {
        using var admin = await AdminHarness.StartAsync(sql, settings: new() { ["Mailgate:Admin:MaxFailuresPerAddress"] = "3" });
        var attacker = admin.NewBrowser("10.0.0.50");
        for (var i = 0; i < 3; i++)
        {
            await SetupAsync(admin, attacker, Fields("AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA"));
        }

        await SetupAsync(admin, attacker, Fields(admin.SetupCode!));
        Assert.Equal(0, await UserCountAsync(admin));

        await SetupAsync(admin, admin.NewBrowser("10.0.0.51"), Fields(admin.SetupCode!));
        Assert.Equal(1, await UserCountAsync(admin));
    }

    [Theory]
    [InlineData("short-pass-1", "short-pass-1", "at least 14")]
    [InlineData("a-long-enough-password", "a-different-password", "do not match")]
    public async Task A_password_that_is_too_short_or_not_confirmed_is_refused_and_nothing_is_created(string password, string confirm, string expected)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var (response, html) = await SetupAsync(admin, admin.NewBrowser(), Fields(admin.SetupCode!, password: password, confirm: confirm));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expected, html);
        Assert.Equal(0, await UserCountAsync(admin));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    public async Task A_missing_or_too_short_user_name_is_refused(string user)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        await SetupAsync(admin, admin.NewBrowser(), Fields(admin.SetupCode!, user: user));

        Assert.Equal(0, await UserCountAsync(admin));
    }

    [Fact]
    public async Task Two_setups_at_the_same_moment_end_with_exactly_one_owner()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var a = admin.NewBrowser();
        var b = admin.NewBrowser();
        var (_, pageA) = await admin.GetAsync(a, "/admin/setup");
        var (_, pageB) = await admin.GetAsync(b, "/admin/setup");

        await Task.WhenAll(
            admin.PostAsync(a, "/admin/setup", Fields(admin.SetupCode!, user: "owner-a"), pageA),
            admin.PostAsync(b, "/admin/setup", Fields(admin.SetupCode!, user: "owner-b"), pageB));

        Assert.Equal(1, await UserCountAsync(admin));
    }

    [Fact]
    public async Task An_owner_made_before_the_second_factor_was_removed_signs_in_with_the_password_alone()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        await using (var db = admin.OpenDatabase())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET TwoFactorEnabled = 1");
        }

        await admin.SignInAsync(owner);
    }

    [Fact]
    public async Task Creating_the_owner_is_recorded_in_the_audit_log_with_the_callers_address_and_no_secret()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        await admin.CompleteSetupAsync("the-owner");

        var entries = await new Mailgate.Infrastructure.Audit.SqlAuditLog(new TestDbFactory(admin)).ListAsync(0, 20);

        var created = Assert.Single(entries, e => e.Action == "owner.created");
        Assert.Equal("the-owner", created.Target);
        Assert.Equal("local", created.Address);
        Assert.DoesNotContain(entries, e => (e.Target ?? "").Contains(AdminHarness.Password));
    }

    [Fact]
    public async Task After_a_restart_with_an_owner_no_setup_code_is_issued_and_setup_stays_closed()
    {
        var connection = await sql.CreateDatabaseConnectionStringAsync();
        using (var first = await AdminHarness.StartAsync(sql, connection))
        {
            await first.CompleteSetupAsync();
        }

        using var second = await AdminHarness.StartAsync(sql, connection);

        Assert.Null(second.SetupCode);
        Assert.Equal(HttpStatusCode.NotFound, (await second.NewBrowser().GetAsync("/admin/setup")).StatusCode);
    }

    [Fact]
    public async Task The_documented_host_side_reset_removes_the_owner_so_nobody_can_sign_in_until_setup_is_done_again()
    {
        var connection = await sql.CreateDatabaseConnectionStringAsync();
        OwnerCredentials owner;
        using (var first = await AdminHarness.StartAsync(sql, connection))
        {
            owner = await first.CompleteSetupAsync();
            await using var db = first.OpenDatabase();
            // This statement is copied from deploy/README.md ("Reset the owner").
            await db.Database.ExecuteSqlRawAsync("DELETE FROM AspNetUsers");
        }

        using var second = await AdminHarness.StartAsync(sql, connection);
        var attempt = await second.SubmitAsync(second.NewBrowser(), "/admin/signin", "/admin/signin", new Dictionary<string, string>
        {
            ["UserName"] = owner.UserName, ["Password"] = owner.Password,
        });
        Assert.Equal(HttpStatusCode.OK, attempt.Response.StatusCode);

        Assert.NotNull(second.SetupCode);
        Assert.Equal(HttpStatusCode.OK, (await second.NewBrowser().GetAsync("/admin/setup")).StatusCode);
        var again = await second.CompleteSetupAsync("new-owner");
        await second.SignInAsync(again);
    }
}

/// <summary>Lets a test read the audit log of a running application's database.</summary>
internal sealed class TestDbFactory(AdminHarness admin) : IDbContextFactory<Mailgate.Infrastructure.Data.MailgateDbContext>
{
    public Mailgate.Infrastructure.Data.MailgateDbContext CreateDbContext() => admin.OpenDatabase();
}
