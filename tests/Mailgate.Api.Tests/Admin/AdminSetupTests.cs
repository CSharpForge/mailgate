using System.Net;
using Mailgate.Api.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-004, ADM-005, ADM-050 to ADM-057: creating the one owner account on the first-run setup page.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminSetupTests(SqlServerFixture sql)
{
    private static Dictionary<string, string> Begin(string code, string user = "owner", string password = AdminHarness.Password, string? confirm = null) => new()
    {
        ["SetupCode"] = code,
        ["UserName"] = user,
        ["Password"] = password,
        ["ConfirmPassword"] = confirm ?? password,
    };

    private static Task<(HttpResponseMessage Response, string Html)> BeginAsync(AdminHarness admin, HttpClient browser, Dictionary<string, string> fields) =>
        admin.SubmitAsync(browser, "/admin/setup", "/admin/setup?handler=Begin", fields);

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
        var result = await BeginAsync(second, second.NewBrowser(), Begin(oldCode));

        Assert.NotEqual(oldCode, second.SetupCode);
        Assert.Equal(HttpStatusCode.OK, result.Response.StatusCode);
        Assert.Contains("setup code", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("authenticator-key", result.Html);
        Assert.Empty(await second.OpenDatabase().Users.ToListAsync());
    }

    [Fact]
    public async Task The_whole_setup_creates_one_owner_with_a_hashed_password_and_two_factor_on()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var owner = await admin.CompleteSetupAsync("the-owner");

        await using var db = admin.OpenDatabase();
        var user = await db.Users.SingleAsync();
        Assert.Equal("the-owner", user.UserName);
        Assert.True(user.TwoFactorEnabled);
        Assert.NotNull(user.PasswordHash);
        Assert.DoesNotContain(AdminHarness.Password, user.PasswordHash);
        Assert.Equal(10, owner.RecoveryCodes.Count);
        Assert.Equal(10, owner.RecoveryCodes.Distinct().Count());
    }

    [Fact]
    public async Task The_setup_page_shows_the_secret_key_as_text_and_no_qr_code_or_script()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var (response, html) = await BeginAsync(admin, admin.NewBrowser(), Begin(admin.SetupCode!));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("id=\"authenticator-key\">[A-Z2-7 ]{32,}<", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<canvas", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Once_an_owner_exists_the_setup_page_and_its_actions_answer_like_an_unknown_path_and_the_code_is_dead()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var code = admin.SetupCode!;
        await admin.CompleteSetupAsync();
        var browser = admin.NewBrowser();
        var (_, page) = await admin.GetAsync(browser, "/admin/signin");

        var get = await browser.GetAsync("/admin/setup");
        var post = await admin.PostAsync(browser, "/admin/setup?handler=Begin", Begin(code, "second-owner"), page);
        var complete = await admin.PostAsync(browser, "/admin/setup?handler=Complete", new Dictionary<string, string> { ["Step"] = "x", ["Code"] = "123456" }, page);

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, complete.Response.StatusCode);
        Assert.Equal(1, await admin.OpenDatabase().Users.CountAsync());
        Assert.Equal(1, admin.Factory.Logs.Lines.Count(l => l.Contains(code)));
    }

    [Fact]
    public async Task A_wrong_setup_code_is_refused_creates_nothing_and_is_logged_without_the_typed_code()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        const string typed = "WRNG-CODE-WRNG-CODE-WRNG-CODE-WRNG-CODE";

        var (response, html) = await BeginAsync(admin, admin.NewBrowser(), Begin(typed));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("authenticator-key", html);
        Assert.Empty(await admin.OpenDatabase().Users.ToListAsync());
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
            await BeginAsync(admin, attacker, Begin("AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA"));
        }

        var blocked = await BeginAsync(admin, attacker, Begin(admin.SetupCode!));
        var elsewhere = await BeginAsync(admin, admin.NewBrowser("10.0.0.51"), Begin(admin.SetupCode!));

        Assert.DoesNotContain("authenticator-key", blocked.Html);
        Assert.Contains("authenticator-key", elsewhere.Html);
    }

    [Theory]
    [InlineData("short-pass-1", "short-pass-1", "at least 14")]
    [InlineData("a-long-enough-password", "a-different-password", "do not match")]
    public async Task A_password_that_is_too_short_or_not_confirmed_is_refused_and_nothing_is_created(string password, string confirm, string expected)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var (response, html) = await BeginAsync(admin, admin.NewBrowser(), Begin(admin.SetupCode!, password: password, confirm: confirm));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expected, html);
        Assert.DoesNotContain("authenticator-key", html);
        Assert.Empty(await admin.OpenDatabase().Users.ToListAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    public async Task A_missing_or_too_short_user_name_is_refused(string user)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var (_, html) = await BeginAsync(admin, admin.NewBrowser(), Begin(admin.SetupCode!, user: user));

        Assert.DoesNotContain("authenticator-key", html);
        Assert.Empty(await admin.OpenDatabase().Users.ToListAsync());
    }

    [Fact]
    public async Task A_wrong_authenticator_code_does_not_finish_setup_and_the_account_cannot_sign_in()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var browser = admin.NewBrowser();
        var begin = await BeginAsync(admin, browser, Begin(admin.SetupCode!));
        var key = AdminHarness.KeyFrom(begin.Html);
        var wrong = Totp.Code(key, DateTimeOffset.UtcNow.AddHours(-5));

        var complete = await admin.PostAsync(browser, "/admin/setup?handler=Complete",
            new Dictionary<string, string> { ["Step"] = AdminHarness.StepFrom(begin.Html), ["Code"] = wrong }, begin.Html);

        Assert.Equal(HttpStatusCode.OK, complete.Response.StatusCode);
        Assert.Empty(AdminHarness.RecoveryCodesFrom(complete.Html));
        Assert.False((await admin.OpenDatabase().Users.SingleAsync()).TwoFactorEnabled);

        var signIn = await admin.SubmitAsync(admin.NewBrowser(), "/admin/signin", "/admin/signin", new Dictionary<string, string>
        {
            ["UserName"] = "owner", ["Password"] = AdminHarness.Password, ["Code"] = Totp.Code(key, DateTimeOffset.UtcNow),
        });
        Assert.Equal(HttpStatusCode.OK, signIn.Response.StatusCode); // refused, not redirected into the interface
        Assert.True(admin.SetupCode is not null);
    }

    [Fact]
    public async Task An_unfinished_setup_can_be_restarted_and_leaves_only_the_new_account()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        await BeginAsync(admin, admin.NewBrowser(), Begin(admin.SetupCode!, user: "first-try"));

        var owner = await admin.CompleteSetupAsync("second-try");

        var users = await admin.OpenDatabase().Users.ToListAsync();
        var user = Assert.Single(users);
        Assert.Equal("second-try", user.UserName);
        Assert.True(user.TwoFactorEnabled);
        Assert.Equal(10, owner.RecoveryCodes.Count);
    }

    [Fact]
    public async Task Two_setups_that_overlap_end_with_exactly_one_owner()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var a = admin.NewBrowser();
        var b = admin.NewBrowser();
        var beginA = await BeginAsync(admin, a, Begin(admin.SetupCode!, user: "owner-a"));
        var beginB = await BeginAsync(admin, b, Begin(admin.SetupCode!, user: "owner-b"));

        var finish = await Task.WhenAll(
            Complete(admin, a, beginA.Html),
            Complete(admin, b, beginB.Html));

        var owners = await admin.OpenDatabase().Users.Where(u => u.TwoFactorEnabled).ToListAsync();
        Assert.Single(owners);
        Assert.Single(finish, f => f.Count == 10);
    }

    private static async Task<IReadOnlyList<string>> Complete(AdminHarness admin, HttpClient browser, string beginHtml)
    {
        var key = AdminHarness.KeyFrom(beginHtml);
        var result = await admin.PostAsync(browser, "/admin/setup?handler=Complete",
            new Dictionary<string, string> { ["Step"] = AdminHarness.StepFrom(beginHtml), ["Code"] = Totp.Code(key, DateTimeOffset.UtcNow) }, beginHtml);
        return AdminHarness.RecoveryCodesFrom(result.Html);
    }

    [Fact]
    public async Task Creating_the_owner_is_recorded_in_the_audit_log_with_the_callers_address_and_no_secret()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync("the-owner");

        var entries = await new Mailgate.Infrastructure.Audit.SqlAuditLog(new TestDbFactory(admin)).ListAsync(0, 20);

        var created = Assert.Single(entries, e => e.Action == "owner.created");
        Assert.Equal("the-owner", created.Target);
        Assert.Equal("local", created.Address);
        Assert.DoesNotContain(entries, e => (e.Target ?? "").Contains(AdminHarness.Password) || (e.Target ?? "").Contains(owner.Key));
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
            ["UserName"] = owner.UserName, ["Password"] = owner.Password, ["Code"] = Totp.Code(owner.Key, DateTimeOffset.UtcNow),
        });
        Assert.Equal(HttpStatusCode.OK, attempt.Response.StatusCode);

        Assert.NotNull(second.SetupCode);
        Assert.Equal(HttpStatusCode.OK, (await second.NewBrowser().GetAsync("/admin/setup")).StatusCode);
        var again = await second.CompleteSetupAsync("new-owner");
        Assert.Equal(10, again.RecoveryCodes.Count);
    }
}

/// <summary>Lets a test read the audit log of a running application's database.</summary>
internal sealed class TestDbFactory(AdminHarness admin) : IDbContextFactory<Mailgate.Infrastructure.Data.MailgateDbContext>
{
    public Mailgate.Infrastructure.Data.MailgateDbContext CreateDbContext() => admin.OpenDatabase();
}
