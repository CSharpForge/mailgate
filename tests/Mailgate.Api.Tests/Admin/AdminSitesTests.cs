using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Mailgate.Api.Tests.Data;
using Mailgate.Core.Sites;
using Mailgate.Infrastructure.Audit;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-010 to ADM-014, ADM-019, ADM-040, ADM-042: the sites pages. Changes take effect for the next request of the site API.</summary>
[Collection(SqlServerCollection.Name)]
public partial class AdminSitesTests(SqlServerFixture sql)
{
    private static Dictionary<string, string> Fields(string id = "new-site", string name = "New Site", string replyTo = "owner@example.test", string rate = "60", string networks = "", string from = "support@new-site.test") =>
        new() { ["Id"] = id, ["DisplayName"] = name, ["ReplyTo"] = replyTo, ["RatePerMinute"] = rate, ["AllowedNetworks"] = networks, ["FromAddress"] = from };

    private static string KeyIn(string html) =>
        SiteKeyRegex().Match(html) is { Success: true } m ? m.Groups[1].Value : throw new InvalidOperationException("No site key in the page.");

    [GeneratedRegex("id=\"site-key\">([0-9a-f]{64})<")]
    private static partial Regex SiteKeyRegex();

    [GeneratedRegex("data-field=\"([A-Za-z]+)\"")]
    private static partial Regex ErrorFieldRegex();

    private static List<string> ErrorFields(string html) => ErrorFieldRegex().Matches(html).Select(m => m.Groups[1].Value).Order().ToList();

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hi", textBody = "Hi" }),
        };
        request.Headers.Add("X-Api-Key", key);
        return (await client.SendAsync(request)).StatusCode;
    }

    private async Task<(AdminHarness Admin, HttpClient Browser, HttpClient Api)> StartSignedInAsync()
    {
        var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var browser = await admin.SignInAsync(owner, "10.0.0.5");
        return (admin, browser, admin.NewBrowser());
    }

    private static Task<(HttpResponseMessage Response, string Html)> CreateAsync(AdminHarness admin, HttpClient browser, Dictionary<string, string> fields) =>
        admin.SubmitAsync(browser, "/admin/sites/new", "/admin/sites/new", fields);

    private static Task<(HttpResponseMessage Response, string Html)> PostToEditAsync(
        AdminHarness admin, HttpClient browser, string id, string? handler, Dictionary<string, string> fields) =>
        admin.SubmitAsync(browser, $"/admin/sites/edit?id={id}", $"/admin/sites/edit?id={id}" + (handler is null ? "" : $"&handler={handler}"), fields);

    private static IReadOnlyList<Mailgate.Core.Admin.AuditEntry> Audit(AdminHarness admin) =>
        new SqlAuditLog(new TestDbFactory(admin)).ListAsync(0, 100).GetAwaiter().GetResult();

    [Fact]
    public async Task The_list_shows_every_site_with_its_settings_and_never_a_key_or_a_hash()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;

        var (response, html) = await admin.GetAsync(browser, "/admin/sites");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var id in new[] { "site-a", "site-b", "site-limited" })
        {
            Assert.Contains($">{id}<", html);
        }

        Assert.Contains("Site A", html);
        Assert.Contains("reply-a@example.test", html);
        Assert.Contains("Enabled", html);
        Assert.Contains("/admin/sites/new", html);
        Assert.Contains("/admin/sites/edit?id=site-a", html);
        foreach (var key in new[] { MailgateFactory.KeyA, MailgateFactory.KeyB, MailgateFactory.KeyLimited })
        {
            Assert.DoesNotContain(key, html);
            Assert.DoesNotContain(ApiKeyAuthenticator.Hash(key), html);
        }
    }

    [Fact]
    public async Task Creating_a_site_shows_its_key_once_and_the_key_works_at_once_while_only_the_hash_is_kept()
    {
        var (admin, browser, api) = await StartSignedInAsync();
        using var _ = admin;

        var (response, html) = await CreateAsync(admin, browser, Fields(networks: "10.0.0.0/8"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var key = KeyIn(html);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(api, key)); // bound to 10.0.0.0/8: a local caller is outside it
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(admin.NewBrowser("10.1.2.3"), key));

        await using var db = admin.OpenDatabase();
        var row = await db.Sites.SingleAsync(s => s.Id == "new-site");
        Assert.Equal(ApiKeyAuthenticator.Hash(key), row.ApiKeySha256);
        Assert.Equal("10.0.0.0/8", row.AllowedNetworks);
        Assert.True(row.Enabled);

        var (_, list) = await admin.GetAsync(browser, "/admin/sites");
        var (_, edit) = await admin.GetAsync(browser, "/admin/sites/edit?id=new-site");
        foreach (var page in new[] { list, edit })
        {
            Assert.DoesNotContain(key, page);
            Assert.DoesNotContain(row.ApiKeySha256, page);
        }
    }

    [Fact]
    public async Task Creating_a_site_is_audited_without_the_key_or_hash()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;

        var (_, html) = await CreateAsync(admin, browser, Fields());

        var entry = Assert.Single(Audit(admin), e => e.Action == "site.created");
        Assert.Equal(("new-site", "10.0.0.5"), (entry.Target, entry.Address));
        Assert.DoesNotContain(KeyIn(html), entry.ToString());
        Assert.DoesNotContain(ApiKeyAuthenticator.Hash(KeyIn(html)), entry.ToString());
    }

    [Fact]
    public async Task A_form_with_problems_creates_nothing_and_names_each_field()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;

        var (response, html) = await CreateAsync(admin, browser, Fields(id: "bad id", name: "", replyTo: "nope", rate: "0", networks: "garbage"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["AllowedNetworks", "DisplayName", "Id", "RatePerMinute", "ReplyTo"], ErrorFields(html));
        Assert.DoesNotMatch("id=\"site-key\"", html);
        await using var db = admin.OpenDatabase();
        Assert.DoesNotContain(await db.Sites.ToListAsync(), s => s.Id == "bad id");
        Assert.Equal(3, await db.Sites.CountAsync());
        Assert.DoesNotContain(Audit(admin), e => e.Action == "site.created");
    }

    [Fact]
    public async Task A_taken_id_is_refused_in_any_letter_case()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;

        var (_, html) = await CreateAsync(admin, browser, Fields(id: "SITE-A"));

        Assert.Equal(["Id"], ErrorFields(html));
        Assert.Equal(3, await admin.OpenDatabase().Sites.CountAsync());
    }

    [Fact]
    public async Task Text_typed_into_a_form_is_shown_encoded_never_as_markup()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;

        await CreateAsync(admin, browser, Fields(name: "<script>alert(1)</script> & co"));
        var (_, list) = await admin.GetAsync(browser, "/admin/sites");
        var (_, edit) = await admin.GetAsync(browser, "/admin/sites/edit?id=new-site");

        foreach (var page in new[] { list, edit })
        {
            Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; co", page);
        }
    }

    [Fact]
    public async Task Editing_changes_the_settings_and_the_new_rate_limit_applies_to_the_very_next_request()
    {
        var (admin, browser, api) = await StartSignedInAsync();
        using var _ = admin;
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(api, MailgateFactory.KeyA)); // the old limit (100) is now in use

        var (response, html) = await PostToEditAsync(admin, browser, "site-a", null,
            new() { ["DisplayName"] = "Renamed A", ["ReplyTo"] = "", ["FromAddress"] = MailgateFactory.SenderAddress, ["RatePerMinute"] = "1", ["AllowedNetworks"] = "10.0.0.0/8\n192.168.0.5" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Saved", html);
        await using var db = admin.OpenDatabase();
        var row = await db.Sites.SingleAsync(s => s.Id == "site-a");
        Assert.Equal(("Renamed A", null, 1, "10.0.0.0/8,192.168.0.5"), (row.DisplayName, row.ReplyTo, row.RatePerMinute, row.AllowedNetworks));
        Assert.Equal(ApiKeyAuthenticator.Hash(MailgateFactory.KeyA), row.ApiKeySha256);

        // Bound to 10.0.0.0/8 now: the API client has no address, so it is local, which that site list does not include.
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(api, MailgateFactory.KeyA));
        var elsewhere = admin.NewBrowser("10.1.2.3");
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(elsewhere, MailgateFactory.KeyA));
        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(elsewhere, MailgateFactory.KeyA));
        Assert.Contains(Audit(admin), e => e.Action == "site.updated" && e.Target == "site-a");
    }

    [Fact]
    public async Task An_edit_with_a_problem_is_refused_naming_the_field_and_changes_nothing()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;
        var before = await admin.OpenDatabase().Sites.AsNoTracking().SingleAsync(s => s.Id == "site-a");

        var (response, html) = await PostToEditAsync(admin, browser, "site-a", null,
            new() { ["DisplayName"] = "Changed", ["ReplyTo"] = "not an address", ["FromAddress"] = MailgateFactory.SenderAddress, ["RatePerMinute"] = "5", ["AllowedNetworks"] = "" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["ReplyTo"], ErrorFields(html));
        var after = await admin.OpenDatabase().Sites.AsNoTracking().SingleAsync(s => s.Id == "site-a");
        Assert.Equal((before.DisplayName, before.ReplyTo, before.RatePerMinute), (after.DisplayName, after.ReplyTo, after.RatePerMinute));
        Assert.DoesNotContain(Audit(admin), e => e.Action == "site.updated");
    }

    [Fact]
    public async Task Rotating_a_key_needs_the_confirmation_then_shows_the_new_key_once_and_stops_the_old_one()
    {
        var (admin, browser, api) = await StartSignedInAsync();
        using var _ = admin;

        var unconfirmed = await PostToEditAsync(admin, browser, "site-a", "Rotate", new());
        Assert.DoesNotMatch("id=\"site-key\"", unconfirmed.Html);
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(api, MailgateFactory.KeyA));

        var (response, html) = await PostToEditAsync(admin, browser, "site-a", "Rotate", new() { ["Confirm"] = "yes" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var newKey = KeyIn(html);
        Assert.NotEqual(MailgateFactory.KeyA, newKey);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(api, MailgateFactory.KeyA));
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(api, newKey));
        var (_, again) = await admin.GetAsync(browser, "/admin/sites/edit?id=site-a");
        Assert.DoesNotContain(newKey, again);
        var entry = Assert.Single(Audit(admin), e => e.Action == "site.key_rotated");
        Assert.Equal("site-a", entry.Target);
        Assert.DoesNotContain(newKey, entry.ToString());
    }

    [Fact]
    public async Task Disabling_makes_the_key_an_unknown_key_and_enabling_brings_it_back_without_touching_other_sites()
    {
        var (admin, browser, api) = await StartSignedInAsync();
        using var _ = admin;

        var (disabled, _) = await PostToEditAsync(admin, browser, "site-a", "Disable", new());
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(api, MailgateFactory.KeyA));
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(api, MailgateFactory.KeyB));
        var (_, list) = await admin.GetAsync(browser, "/admin/sites");
        Assert.Contains("Disabled", list);
        Assert.Equal(1, await admin.OpenDatabase().Sites.CountAsync(s => s.Id == "site-a"));

        await PostToEditAsync(admin, browser, "site-a", "Enable", new());

        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(api, MailgateFactory.KeyA));
        var actions = Audit(admin).Where(e => e.Target == "site-a").Select(e => e.Action).ToList();
        Assert.Contains("site.disabled", actions);
        Assert.Contains("site.enabled", actions);
    }

    [Fact]
    public async Task A_site_that_does_not_exist_gives_404_on_every_page_and_action()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;
        var (_, page) = await admin.GetAsync(browser, "/admin/sites/new");

        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/admin/sites/edit?id=nope")).StatusCode);
        foreach (var handler in new string?[] { null, "Rotate", "Disable", "Enable" })
        {
            var url = "/admin/sites/edit?id=nope" + (handler is null ? "" : "&handler=" + handler);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(browser, url, new Dictionary<string, string> { ["Confirm"] = "yes", ["DisplayName"] = "x", ["RatePerMinute"] = "1" }, page)).Response.StatusCode);
        }
    }

    [Fact]
    public async Task Without_a_session_the_pages_redirect_to_sign_in_and_the_actions_are_refused()
    {
        var (admin, _, _) = await StartSignedInAsync();
        using var _ = admin;
        var visitor = admin.NewBrowser();
        var (_, page) = await admin.GetAsync(visitor, "/admin/signin");

        foreach (var path in new[] { "/admin/sites", "/admin/sites/new", "/admin/sites/edit?id=site-a" })
        {
            var response = await visitor.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
        }

        foreach (var url in new[] { "/admin/sites/new", "/admin/sites/edit?id=site-a", "/admin/sites/edit?id=site-a&handler=Rotate", "/admin/sites/edit?id=site-a&handler=Disable" })
        {
            var (response, _) = await admin.PostAsync(visitor, url, new Dictionary<string, string>(), page);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.Equal(3, await admin.OpenDatabase().Sites.CountAsync());
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(visitor, MailgateFactory.KeyA));
    }

    [Fact]
    public async Task A_post_without_a_valid_antiforgery_token_is_refused_and_changes_nothing()
    {
        var (admin, browser, api) = await StartSignedInAsync();
        using var _ = admin;
        var (_, page) = await admin.GetAsync(browser, "/admin/sites/new");

        var (create, _) = await admin.PostAsync(browser, "/admin/sites/new", Fields(), page, withToken: false);
        var (disable, _) = await admin.PostAsync(browser, "/admin/sites/edit?id=site-a&handler=Disable", new Dictionary<string, string>(), page, withToken: false);
        var (rotate, _) = await admin.PostAsync(browser, "/admin/sites/edit?id=site-a&handler=Rotate", new Dictionary<string, string> { ["Confirm"] = "yes" }, page, withToken: false);

        Assert.All(new[] { create, disable, rotate }, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Equal(3, await admin.OpenDatabase().Sites.CountAsync());
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(api, MailgateFactory.KeyA));
    }

    [Fact]
    public async Task The_sites_pages_use_no_script_and_load_nothing_from_another_host()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;

        foreach (var path in new[] { "/admin/sites", "/admin/sites/new", "/admin/sites/edit?id=site-a" })
        {
            var (response, html) = await admin.GetAsync(browser, path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"(?i)(src|href|action)\s*=\s*""(https?:)?//", html);
        }
    }


    // SIT-010, ADM-010 to ADM-012: a site's own From address on the sites pages.
    [Fact]
    public async Task A_site_can_be_given_its_own_from_address_which_the_list_shows_and_a_bad_one_is_refused()
    {
        var (admin, browser, _) = await StartSignedInAsync();
        using var _ = admin;

        var withFrom = Fields(id: "own-from");
        withFrom["FromAddress"] = "support@alpha-site.test";
        var (created, _) = await CreateAsync(admin, browser, withFrom);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var (_, list) = await admin.GetAsync(browser, "/admin/sites");
        Assert.Contains("support@alpha-site.test", list);
        Assert.Contains(MailgateFactory.SenderAddress, list); // the configured sites' own address
        Assert.DoesNotContain("Shared", list);

        var withoutFrom = Fields(id: "no-from", from: "");
        var (refusedNew, refusedNewHtml) = await CreateAsync(admin, browser, withoutFrom);
        Assert.Equal(["FromAddress"], ErrorFields(refusedNewHtml)); // SIT-010: required, there is no shared From address

        var (_, refused) = await PostToEditAsync(admin, browser, "own-from", null,
            new() { ["DisplayName"] = "New Site", ["ReplyTo"] = "", ["FromAddress"] = "not an address", ["RatePerMinute"] = "60", ["AllowedNetworks"] = "" });
        Assert.Equal(["FromAddress"], ErrorFields(refused));

        var (_, saved) = await PostToEditAsync(admin, browser, "own-from", null,
            new() { ["DisplayName"] = "New Site", ["ReplyTo"] = "", ["FromAddress"] = "no-reply@beta-site.test", ["RatePerMinute"] = "60", ["AllowedNetworks"] = "" });
        Assert.Contains("Saved", saved);
        await using var db = admin.OpenDatabase();
        Assert.Equal("no-reply@beta-site.test", (await db.Sites.SingleAsync(s => s.Id == "own-from")).FromAddress);
    }
}
