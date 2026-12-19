using System.Net;
using System.Net.Http.Json;
using Mailgate.Api.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>TPL-008 to TPL-010: the Templates pages, through the real pipeline and a real database, and a site sending with the result.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminTemplatesTests(SqlServerFixture sql)
{
    private const string Caller = "10.0.0.5";

    private static Dictionary<string, string> Fields(string site = "site-a", string name = "welcome", string subject = "Welcome, {{name}}") =>
        new() { ["SiteId"] = site, ["Name"] = name, ["Subject"] = subject, ["HtmlBody"] = "<p>Hi {{ name }}, <a href=\"{{link}}\">go</a></p>", ["TextBody"] = "Hi {{name}}" };

    private async Task<(AdminHarness Admin, HttpClient Browser)> StartAsync()
    {
        var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        return (admin, await admin.SignInAsync(owner, Caller));
    }

    private static async Task<List<string>> AuditAsync(AdminHarness admin)
    {
        await using var ctx = admin.OpenDatabase();
        return await ctx.AuditEntries.OrderBy(a => a.Id).Select(a => a.Action + " " + a.Target).ToListAsync();
    }

    private static async Task<string> CreateAsync(AdminHarness admin, HttpClient browser)
    {
        var (response, _) = await admin.SubmitAsync(browser, "/admin/templates/edit", "/admin/templates/edit", Fields());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    [Theory]
    [InlineData("/admin/templates")]
    [InlineData("/admin/templates/edit")]
    public async Task The_pages_need_a_signed_in_owner(string path)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser(Caller).GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task A_template_is_created_listed_and_used_by_its_site_and_the_change_is_audited()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var location = await CreateAsync(admin, browser);
        var (_, saved) = await admin.GetAsync(browser, location);
        var (_, list) = await admin.GetAsync(browser, "/admin/templates");

        Assert.Contains("data-result=\"saved\"", saved);
        Assert.Contains("data-template=\"site-a/welcome\"", list);
        Assert.Contains("href=\"/admin/templates\" aria-current", list);
        Assert.Equal(["template.created site-a/welcome"], (await AuditAsync(admin)).Where(a => a.StartsWith("template.", StringComparison.Ordinal)));

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", template = "welcome", values = new { name = "Ada", link = "https://example.test/go" } }),
        };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
        var sent = await admin.NewBrowser().SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        await using var ctx = admin.OpenDatabase();
        var message = await ctx.Messages.SingleAsync();
        Assert.Equal("Welcome, Ada", message.Email.Subject);
    }

    [Fact]
    public async Task A_refused_form_names_its_fields_and_stores_nothing()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (response, html) = await admin.SubmitAsync(browser, "/admin/templates/edit", "/admin/templates/edit",
            Fields(site: "", name: "Bad Name", subject: "Hi {{name}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-field=\"SiteId\"", html);
        Assert.Contains("data-field=\"Name\"", html);
        Assert.Contains("data-field=\"Subject\"", html);
        await using var ctx = admin.OpenDatabase();
        Assert.Empty(await ctx.Templates.ToListAsync());
    }

    [Fact]
    public async Task The_page_previews_with_sample_values_showing_HTML_as_source_and_changes_nothing()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var location = await CreateAsync(admin, browser);
        var audited = (await AuditAsync(admin)).Count;

        var (_, page) = await admin.GetAsync(browser, location);
        Assert.Contains("name=\"sample[name]\"", page);
        Assert.Contains("name=\"sample[link]\"", page);

        var (_, preview) = await admin.PostAsync(browser, location + "&handler=Preview",
            new Dictionary<string, string> { ["sample[name]"] = "<b>Ada</b>", ["sample[link]"] = "https://example.test/x" }, page);

        Assert.Contains("data-preview-part=\"subject\">Welcome, &lt;b&gt;Ada&lt;/b&gt;<", preview);
        Assert.Contains("&lt;p&gt;Hi &amp;lt;b&amp;gt;Ada&amp;lt;/b&amp;gt;", preview); // the encoded HTML, shown as text
        Assert.DoesNotContain("<b>Ada</b>", preview);
        Assert.Equal(audited, (await AuditAsync(admin)).Count);

        var (_, missing) = await admin.PostAsync(browser, location + "&handler=Preview", new Dictionary<string, string> { ["sample[name]"] = "Ada" }, page);
        Assert.Contains("data-field=\"Values\"", missing);
    }

    [Fact]
    public async Task An_edit_keeps_the_site_and_a_removal_needs_the_confirmation()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var location = await CreateAsync(admin, browser);

        var (edited, _) = await admin.SubmitAsync(browser, location, location, Fields(site: "site-b", name: "hello", subject: "Hello"));
        Assert.Equal(HttpStatusCode.Redirect, edited.StatusCode);

        var (_, unconfirmed) = await admin.SubmitAsync(browser, location, location + "&handler=Remove", new Dictionary<string, string>());
        Assert.Contains("data-field=\"Confirm\"", unconfirmed);

        var (removed, _) = await admin.SubmitAsync(browser, location, location + "&handler=Remove", new Dictionary<string, string> { ["Confirm"] = "yes" });
        Assert.Equal("/admin/templates?removed=site-a%2Fhello", removed.Headers.Location!.OriginalString);

        var gone = await browser.GetAsync(location);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal(
            ["template.created site-a/welcome", "template.updated site-a/hello", "template.removed site-a/hello"],
            (await AuditAsync(admin)).Where(a => a.StartsWith("template.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_form_without_its_antiforgery_token_is_refused()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var (_, page) = await admin.GetAsync(browser, "/admin/templates/edit");

        var (response, _) = await admin.PostAsync(browser, "/admin/templates/edit", Fields(), page, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var ctx = admin.OpenDatabase();
        Assert.Empty(await ctx.Templates.ToListAsync());
    }
}
