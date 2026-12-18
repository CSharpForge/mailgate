using Mailgate.Api.Tests.Data;
using System.Net;
using Mailgate.Core.Queue;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>PRV-022 to PRV-027: the test send page, through the real pipeline and a real database.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminProviderTestTests(SqlServerFixture sql)
{
    private const string Caller = "10.0.0.5";
    private const string Recipient = "owner@example.test";

    private async Task<(AdminHarness Admin, HttpClient Browser)> StartAsync()
    {
        var admin = await AdminHarness.StartAsync(sql, extraProviders: ["beta"]);
        var owner = await admin.CompleteSetupAsync();
        return (admin, await admin.SignInAsync(owner, Caller));
    }

    private static Dictionary<string, string> Fields(string site = "site-a", string to = Recipient) => new()
    {
        ["SiteId"] = site,
        ["Recipient"] = to,
    };

    [Fact]
    public async Task The_page_needs_a_signed_in_owner()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser(Caller).GetAsync("/admin/providers/test?name=test");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_providers_page_links_to_a_test_for_each_provider_and_the_form_offers_the_sites()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, list) = await admin.GetAsync(browser, "/admin/providers");
        var (response, html) = await admin.GetAsync(browser, "/admin/providers/test?name=beta");

        Assert.Contains("href=\"/admin/providers/test?name=test\"", list);
        Assert.Contains("href=\"/admin/providers/test?name=beta\"", list);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<option value=\"site-a\"", html);
        Assert.Contains("<option value=\"site-b\"", html);
    }

    [Fact]
    public async Task A_provider_that_is_not_in_rotation_is_not_found()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var (_, page) = await admin.GetAsync(browser, "/admin/providers/test?name=test");

        var get = await browser.GetAsync("/admin/providers/test?name=nope");
        var (post, _) = await admin.PostAsync(browser, "/admin/providers/test?name=nope", Fields(), page);

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public async Task A_test_is_sent_through_that_provider_stored_as_a_test_and_audited()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        admin.Factory.Provider.Enqueue(SendResult.Sent("<test-1@provider>"));

        var (response, html) = await admin.SubmitAsync(browser, "/admin/providers/test?name=test", "/admin/providers/test?name=test", Fields());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-result=\"accepted\"", html);
        Assert.Contains("test-1@provider", html);
        Assert.Contains("href=\"/admin/messages?tests=only\"", html);
        var email = Assert.Single(admin.Factory.Provider.Received);
        Assert.Equal(Recipient, email.To);
        Assert.StartsWith("mailgate test through", email.Subject);

        await using var ctx = admin.OpenDatabase();
        var message = await ctx.Messages.SingleAsync();
        Assert.True(message.IsTest);
        Assert.Equal((MessageStatus.Sent, "test", "site-a"), (message.Status, message.Provider, message.SiteId));
        var audit = await ctx.AuditEntries.SingleAsync(a => a.Action == "provider.test");
        Assert.Equal(("test: site-a", Caller), (audit.Target, audit.Address));
        Assert.DoesNotContain(Recipient, audit.Target);
    }

    [Fact]
    public async Task A_refused_test_shows_the_providers_answer()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        admin.Factory.Provider.Enqueue(SendResult.PermanentFailure("Fake: sender not verified"));

        var (_, html) = await admin.SubmitAsync(browser, "/admin/providers/test?name=test", "/admin/providers/test?name=test", Fields());

        Assert.Contains("data-result=\"refused\"", html);
        Assert.Contains("Fake: sender not verified", html);
    }

    [Fact]
    public async Task An_invalid_recipient_is_named_and_nothing_is_sent()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, html) = await admin.SubmitAsync(browser, "/admin/providers/test?name=test", "/admin/providers/test?name=test", Fields(to: "not an address"));

        Assert.Contains("data-field=\"Recipient\"", html);
        Assert.Contains("value=\"not an address\"", html);
        Assert.Empty(admin.Factory.Provider.Received);
    }

    [Fact]
    public async Task A_second_test_within_a_minute_is_refused()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        await admin.SubmitAsync(browser, "/admin/providers/test?name=test", "/admin/providers/test?name=test", Fields());
        var (_, html) = await admin.SubmitAsync(browser, "/admin/providers/test?name=test", "/admin/providers/test?name=test", Fields());

        Assert.Contains("data-field=\"Provider\"", html);
        Assert.Single(admin.Factory.Provider.Received);
    }

    [Fact]
    public async Task Posting_without_the_antiforgery_token_is_refused()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var (_, page) = await admin.GetAsync(browser, "/admin/providers/test?name=test");

        var (response, _) = await admin.PostAsync(browser, "/admin/providers/test?name=test", Fields(), page, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(admin.Factory.Provider.Received);
    }
}
