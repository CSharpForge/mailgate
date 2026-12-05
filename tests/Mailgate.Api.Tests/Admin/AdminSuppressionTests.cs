using Mailgate.Api.Tests.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Mailgate.Core.Suppression;
using Mailgate.Infrastructure.Audit;
using Mailgate.Infrastructure.Suppression;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-030 to ADM-032, ADM-042: the suppression pages.</summary>
[Collection(SqlServerCollection.Name)]
public partial class AdminSuppressionTests(SqlServerFixture sql)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private async Task<(AdminHarness Admin, HttpClient Browser, SqlSuppressionList List)> StartAsync()
    {
        var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var browser = await admin.SignInAsync(owner, "10.0.0.5");
        return (admin, browser, new SqlSuppressionList(new TestDbFactory(admin)));
    }

    private static IReadOnlyList<Mailgate.Core.Admin.AuditEntry> Audit(AdminHarness admin) =>
        new SqlAuditLog(new TestDbFactory(admin)).ListAsync(0, 100).GetAwaiter().GetResult();

    private static List<string> Addresses(string html) => RowRegex().Matches(html).Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();

    [GeneratedRegex("<tr data-address=\"([^\"]+)\"")]
    private static partial Regex RowRegex();

    private static Task<(HttpResponseMessage Response, string Html)> AddAsync(AdminHarness admin, HttpClient browser, string address) =>
        admin.SubmitAsync(browser, "/admin/suppressions", "/admin/suppressions?handler=Add", new Dictionary<string, string> { ["Address"] = address });

    private static Task<(HttpResponseMessage Response, string Html)> RemoveAsync(AdminHarness admin, HttpClient browser, string address, bool confirm) =>
        admin.SubmitAsync(
            browser,
            $"/admin/suppressions/remove?address={Uri.EscapeDataString(address)}",
            $"/admin/suppressions/remove?address={Uri.EscapeDataString(address)}",
            confirm ? new Dictionary<string, string> { ["Confirm"] = "yes" } : new Dictionary<string, string>());

    [Theory]
    [InlineData("/admin/suppressions")]
    [InlineData("/admin/suppressions/remove?address=a@example.test")]
    public async Task The_pages_need_a_signed_in_owner(string path)
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser("10.0.0.5").GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Lists_entries_newest_first_with_address_reason_source_and_time()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;
        await list.AddAsync("old@example.test", SuppressionReason.HardBounce, "brevo", Now);
        await list.AddAsync("new@example.test", SuppressionReason.Complaint, "mailjet", Now.AddHours(1));

        var (response, html) = await admin.GetAsync(browser, "/admin/suppressions");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["new@example.test", "old@example.test"], Addresses(html));
        foreach (var expected in new[] { "HardBounce", "Complaint", "brevo", "mailjet", "2026-12-04 10:00", "2026-12-04 11:00" })
        {
            Assert.Contains(expected, html);
        }

        Assert.Contains("/admin/suppressions/remove?address=new%40example.test", html);
    }

    [Fact]
    public async Task Searches_by_part_of_an_address_and_pages_keep_the_search()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;
        for (var i = 0; i < 55; i++)
        {
            await list.AddAsync($"anna{i:D2}@example.test", SuppressionReason.Manual, "admin", Now.AddMinutes(i));
        }

        await list.AddAsync("bob@example.test", SuppressionReason.Manual, "admin", Now);

        var (_, first) = await admin.GetAsync(browser, "/admin/suppressions?q=ANNA");
        var (_, second) = await admin.GetAsync(browser, "/admin/suppressions?q=anna&p=2");
        var (_, none) = await admin.GetAsync(browser, "/admin/suppressions?q=nobody");

        Assert.Equal(50, Addresses(first).Count);
        Assert.Equal(5, Addresses(second).Count);
        Assert.DoesNotContain("bob@example.test", first + second);
        Assert.Contains("q=anna", first.ToLowerInvariant());
        Assert.Empty(Addresses(none));
    }

    [Fact]
    public async Task An_address_in_the_page_is_encoded()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;
        await list.AddAsync("<script>x</script>@example.test", SuppressionReason.Manual, "<b>src</b>", Now);

        var (_, html) = await admin.GetAsync(browser, "/admin/suppressions");

        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<b>src", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public async Task Adding_by_hand_stores_the_address_with_reason_manual_and_source_admin_and_audits_it()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;

        var (response, html) = await AddAsync(admin, browser, "  Friend@Example.TEST ");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("friend@example.test", html);
        var entry = await list.FindAsync("friend@example.test");
        Assert.Equal((SuppressionReason.Manual, "admin"), (entry!.Reason, entry.Source));
        var audit = Assert.Single(Audit(admin), e => e.Action == "suppression.added");
        Assert.Equal(("friend@example.test", "10.0.0.5"), (audit.Target, audit.Address));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-address")]
    [InlineData("Name <a@example.test>")]
    [InlineData("a@example.test, b@example.test")]
    public async Task A_bad_address_is_refused_by_field_name_and_changes_nothing(string address)
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;

        var (_, html) = await AddAsync(admin, browser, address);

        Assert.Contains("data-field=\"Address\"", html);
        Assert.Empty((await list.ListAsync(null, 0, 10)).Entries);
        Assert.DoesNotContain(Audit(admin), e => e.Action == "suppression.added");
    }

    [Fact]
    public async Task Adding_an_address_that_is_listed_keeps_the_entry_and_audits_nothing()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;
        await list.AddAsync("a@example.test", SuppressionReason.Complaint, "brevo", Now);

        var (_, html) = await AddAsync(admin, browser, "A@example.test");

        Assert.Contains("already", html, StringComparison.OrdinalIgnoreCase);
        var entry = await list.FindAsync("a@example.test");
        Assert.Equal((SuppressionReason.Complaint, "brevo", Now), (entry!.Reason, entry.Source, entry.CreatedAt));
        Assert.DoesNotContain(Audit(admin), e => e.Action == "suppression.added");
    }

    [Fact]
    public async Task The_remove_page_names_the_address_and_removing_without_confirmation_changes_nothing()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;
        await list.AddAsync("a@example.test", SuppressionReason.Complaint, "brevo", Now);

        var (get, page) = await admin.GetAsync(browser, "/admin/suppressions/remove?address=a%40example.test");
        var (_, refused) = await RemoveAsync(admin, browser, "a@example.test", confirm: false);

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Contains("a@example.test", page);
        Assert.Contains("data-field=\"Confirm\"", refused);
        Assert.NotNull(await list.FindAsync("a@example.test"));
        Assert.DoesNotContain(Audit(admin), e => e.Action == "suppression.removed");
    }

    [Fact]
    public async Task Removing_with_confirmation_takes_effect_for_the_next_send_and_is_audited()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;
        await list.AddAsync("blocked@example.test", SuppressionReason.HardBounce, "brevo", Now);
        var api = admin.NewBrowser();

        async Task<HttpStatusCode> SendAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
            {
                Content = JsonContent.Create(new { to = "blocked@example.test", subject = "Hi", textBody = "Hi" }),
            };
            request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
            return (await api.SendAsync(request)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, await SendAsync());

        var (response, _) = await RemoveAsync(admin, browser, "blocked@example.test", confirm: true);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/suppressions", response.Headers.Location?.OriginalString);
        Assert.Null(await list.FindAsync("blocked@example.test"));
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync());
        var audit = Assert.Single(Audit(admin), e => e.Action == "suppression.removed");
        Assert.Equal(("blocked@example.test", "10.0.0.5"), (audit.Target, audit.Address));
    }

    [Fact]
    public async Task Removing_an_address_that_is_not_listed_is_a_404_and_audits_nothing()
    {
        var (admin, browser, _) = await StartAsync();
        using var _ = admin;

        var get = await admin.GetAsync(browser, "/admin/suppressions/remove?address=nobody%40example.test");
        var (_, page) = await admin.GetAsync(browser, "/admin/suppressions");
        var post = await admin.PostAsync(
            browser, "/admin/suppressions/remove?address=nobody%40example.test", new Dictionary<string, string> { ["Confirm"] = "yes" }, page);

        Assert.Equal(HttpStatusCode.NotFound, get.Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.Response.StatusCode);
        Assert.DoesNotContain(Audit(admin), e => e.Action == "suppression.removed");
    }

    [Fact]
    public async Task A_post_without_the_form_token_is_refused()
    {
        var (admin, browser, list) = await StartAsync();
        using var _ = admin;
        await list.AddAsync("a@example.test", SuppressionReason.Complaint, "brevo", Now);

        var (_, page) = await admin.GetAsync(browser, "/admin/suppressions");
        var result = await admin.PostAsync(
            browser, "/admin/suppressions/remove?address=a%40example.test", new Dictionary<string, string> { ["Confirm"] = "yes" }, page, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, result.Response.StatusCode);
        Assert.NotNull(await list.FindAsync("a@example.test"));
    }
}
