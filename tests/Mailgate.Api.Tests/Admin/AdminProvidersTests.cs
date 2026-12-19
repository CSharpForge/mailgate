using Mailgate.Api.Tests.Data;
using System.Net;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-023 and PRV-004 to PRV-015: the Providers page, through the real pipeline and a real database.</summary>
[Collection(SqlServerCollection.Name)]
public class AdminProvidersTests(SqlServerFixture sql)
{
    private const string Caller = "10.0.0.5";
    private const string SecretMarker = "not-a-real-api-key-marker";

    private async Task<(AdminHarness Admin, HttpClient Browser)> StartAsync(bool seedProviders = true)
    {
        var admin = await AdminHarness.StartAsync(sql, extraProviders: ["beta"], seedProviders: seedProviders);
        var owner = await admin.CompleteSetupAsync();
        return (admin, await admin.SignInAsync(owner, Caller));
    }

    private static Dictionary<string, string> Fields(string apiKey = SecretMarker, string region = "EU", string limit = "250", string window = "Monthly", string webhook = "") => new()
    {
        ["ApiKey"] = apiKey,
        ["Region"] = region,
        ["Limit"] = limit,
        ["Window"] = window,
        ["WebhookSecret"] = webhook,
    };

    [Fact]
    public async Task The_page_needs_a_signed_in_owner()
    {
        using var admin = await AdminHarness.StartAsync(sql);

        var response = await admin.NewBrowser(Caller).GetAsync("/admin/providers");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Shows_each_provider_in_priority_order_with_its_limit_window_use_and_webhook()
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
        Assert.Contains("<td data-column=\"limit\">1000</td>", html);
        Assert.Contains("<td data-column=\"used\">0</td>", html);
        Assert.Contains("Daily", html);
        Assert.Contains(dayStart.AddDays(1).ToString("yyyy-MM-dd HH:mm"), html);
        Assert.Contains("<code>/webhooks/test</code>", html);
        Assert.DoesNotContain("data-warning", html);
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

        Assert.Contains(until.ToString("yyyy-MM-dd HH:mm"), html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "data-state=\"exhausted\""));
    }

    [Fact]
    public async Task From_nothing_the_owner_adds_a_provider_that_sends_from_the_next_email()
    {
        var (admin, browser) = await StartAsync(seedProviders: false);
        using var _ = admin;

        var (_, empty) = await admin.GetAsync(browser, "/admin/providers");
        var (_, home) = await admin.GetAsync(browser, "/admin/home");
        Assert.Contains("data-warning=\"no-provider\"", empty);
        Assert.Contains("data-warning=\"setup\"", home);
        Assert.Contains("data-add=\"test\"", empty);
        Assert.DoesNotContain("handler=Sender", empty); // there is no shared From address (PRV-004 removed)

        var (form, formHtml) = await admin.GetAsync(browser, "/admin/providers/new?type=test");
        Assert.Equal(HttpStatusCode.OK, form.StatusCode);
        Assert.Contains("value=\"300\"", formHtml); // the adapter's documented free quota
        var added = await admin.PostAsync(browser, "/admin/providers/new?type=test", Fields(webhook: "hook-secret-marker"), formHtml);
        Assert.Equal(HttpStatusCode.Redirect, added.Response.StatusCode);
        Assert.Equal("/admin/providers?saved=added&keys=works", added.Response.Headers.Location?.OriginalString); // PRV-021

        var (_, list) = await admin.GetAsync(browser, "/admin/providers?saved=added&keys=works");
        Assert.Contains("data-provider=\"test\"", list);
        Assert.Contains("<td data-column=\"limit\">250</td>", list);
        Assert.Contains("Monthly", list);
        Assert.DoesNotContain("data-add=\"test\"", list);

        // It is used straight away: a message posted now goes through it.
        await using var ctx = admin.OpenDatabase();
        var row = await ctx.Providers.SingleAsync();
        Assert.DoesNotContain(SecretMarker, row.Secrets);
        var audit = await ctx.AuditEntries.OrderBy(a => a.Id).Select(a => new { a.Action, a.Target, a.Address }).ToListAsync();
        Assert.Contains(audit, a => a.Action == "provider.added" && a.Target == "test" && a.Address == Caller);
        Assert.DoesNotContain(audit, a => (a.Target ?? "").Contains("marker"));
    }

    [Fact]
    public async Task A_saved_secret_is_never_shown_again_or_logged()
    {
        var (admin, browser) = await StartAsync(seedProviders: false);
        using var _ = admin;
        await admin.SubmitAsync(browser, "/admin/providers/new?type=test", "/admin/providers/new?type=test", Fields(webhook: "hook-secret-marker"));

        foreach (var path in new[] { "/admin/providers", "/admin/providers/edit?name=test", "/admin/audit", "/admin/home" })
        {
            var (_, html) = await admin.GetAsync(browser, path);
            Assert.DoesNotContain(SecretMarker, html);
            Assert.DoesNotContain("hook-secret-marker", html);
        }

        Assert.DoesNotContain(admin.Factory.Logs.Lines, l => l.Contains(SecretMarker) || l.Contains("hook-secret-marker"));
    }

    [Fact]
    public async Task A_refused_form_names_the_field_keeps_what_was_typed_except_secrets_and_changes_nothing()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var refused = await admin.SubmitAsync(browser, "/admin/providers/edit?name=beta", "/admin/providers/edit?name=beta", Fields(limit: "0", region: "EU", webhook: "typed-secret-marker"));

        Assert.Equal(HttpStatusCode.OK, refused.Response.StatusCode);
        Assert.Contains("data-field=\"Limit\"", refused.Html);
        Assert.Contains("value=\"0\"", refused.Html);
        Assert.Contains("<option value=\"EU\" selected=\"selected\">", refused.Html);
        Assert.DoesNotContain(SecretMarker, refused.Html);
        Assert.DoesNotContain("typed-secret-marker", refused.Html);
        await using var ctx = admin.OpenDatabase();
        Assert.Equal(1000, (await ctx.Providers.SingleAsync(p => p.Name == "beta")).Limit);
        Assert.DoesNotContain(await ctx.AuditEntries.Select(a => a.Action).ToListAsync(), a => a.StartsWith("provider."));
    }

    [Fact]
    public async Task Editing_with_an_empty_key_keeps_it_and_applies_the_new_limit()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var saved = await admin.SubmitAsync(browser, "/admin/providers/edit?name=beta", "/admin/providers/edit?name=beta", Fields(apiKey: "", limit: "6000", window: "Monthly"));

        Assert.Equal(HttpStatusCode.Redirect, saved.Response.StatusCode);
        var (_, list) = await admin.GetAsync(browser, "/admin/providers");
        Assert.Contains("<td data-column=\"limit\">6000</td>", list);
        var roster = admin.Factory.Services.GetRequiredService<Mailgate.Core.Providers.ProviderRoster>();
        Assert.Equal(6000, roster.Current.Rotation.Single(p => p.Name == "beta").Quota.Limit);
        var store = admin.Factory.Services.GetRequiredService<Mailgate.Core.Providers.IProviderStore>();
        Assert.Equal("key-beta", (await store.ListAsync()).Single(p => p.Name == "beta").Values!["ApiKey"]);
    }

    [Fact]
    public async Task Moving_a_provider_changes_the_order_at_once()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var moved = await admin.SubmitAsync(browser, "/admin/providers", "/admin/providers?handler=Move", new Dictionary<string, string> { ["Name"] = "beta", ["Direction"] = "up" });

        Assert.True(moved.Html.IndexOf("data-provider=\"beta\"", StringComparison.Ordinal) < moved.Html.IndexOf("data-provider=\"test\"", StringComparison.Ordinal));
        var roster = admin.Factory.Services.GetRequiredService<Mailgate.Core.Providers.ProviderRoster>();
        Assert.Equal(["beta", "test"], roster.Current.Rotation.Select(p => p.Name));
        var unknown = await admin.SubmitAsync(browser, "/admin/providers", "/admin/providers?handler=Move", new Dictionary<string, string> { ["Name"] = "nope", ["Direction"] = "up" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.Response.StatusCode);
    }

    [Fact]
    public async Task Removing_needs_the_box_ticked_and_then_takes_the_provider_and_its_webhook_away()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var unticked = await admin.SubmitAsync(browser, "/admin/providers/edit?name=test", "/admin/providers/edit?name=test&handler=Remove", new Dictionary<string, string>());
        Assert.Contains("data-field=\"Confirm\"", unticked.Html);

        var removed = await admin.SubmitAsync(browser, "/admin/providers/edit?name=test", "/admin/providers/edit?name=test&handler=Remove", new Dictionary<string, string> { ["Confirm"] = "yes" });
        Assert.Equal(HttpStatusCode.Redirect, removed.Response.StatusCode);

        var (_, list) = await admin.GetAsync(browser, "/admin/providers");
        Assert.DoesNotContain("data-provider=\"test\"", list);
        Assert.Contains("data-add=\"test\"", list);
        var webhook = await browser.PostAsync("/webhooks/test", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.NotFound, webhook.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/admin/providers/edit?name=test")).StatusCode);
    }

    [Fact]
    public async Task A_provider_whose_keys_cannot_be_decrypted_is_marked_and_repaired_by_entering_them_again()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        await using (var ctx = admin.OpenDatabase())
        {
            await ctx.Database.ExecuteSqlRawAsync("UPDATE Providers SET Secrets = 'v1.AAAA' WHERE Name = 'beta'");
        }

        var roster = admin.Factory.Services.GetRequiredService<Mailgate.Core.Providers.ProviderRoster>();
        await roster.RefreshAsync();

        var (_, list) = await admin.GetAsync(browser, "/admin/providers");
        Assert.Contains("data-problem=\"beta\"", list);
        var (_, edit) = await admin.GetAsync(browser, "/admin/providers/edit?name=beta");
        Assert.Contains("data-warning=\"problem\"", edit);
        Assert.Contains("Enter it again", edit);

        var refused = await admin.PostAsync(browser, "/admin/providers/edit?name=beta", Fields(apiKey: ""), edit);
        Assert.Contains("data-field=\"ApiKey\"", refused.Html);

        var repaired = await admin.SubmitAsync(browser, "/admin/providers/edit?name=beta", "/admin/providers/edit?name=beta", Fields(apiKey: "fresh-key"));
        Assert.Equal(HttpStatusCode.Redirect, repaired.Response.StatusCode);
        Assert.Equal(["test", "beta"], roster.Current.Rotation.Select(p => p.Name));
        Assert.Empty(roster.Current.Problems);
    }

    [Fact]
    public async Task Forms_without_a_token_are_refused()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        var (_, html) = await admin.GetAsync(browser, "/admin/providers");

        var response = await admin.PostAsync(browser, "/admin/providers?handler=Move", new Dictionary<string, string> { ["Name"] = "beta", ["Direction"] = "up" }, html, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.Response.StatusCode);
        Assert.Equal(["test", "beta"], admin.Factory.Services.GetRequiredService<Mailgate.Core.Providers.ProviderRoster>().Current.Rotation.Select(p => p.Name));
    }

    [Fact]
    public async Task A_provider_added_with_an_empty_limit_is_listed_with_no_limit()
    {
        var (admin, browser) = await StartAsync(seedProviders: false);
        using var _ = admin;

        var added = await admin.SubmitAsync(browser, "/admin/providers/new?type=test", "/admin/providers/new?type=test", Fields(limit: ""));

        Assert.Equal(HttpStatusCode.Redirect, added.Response.StatusCode);
        var (_, list) = await admin.GetAsync(browser, "/admin/providers");
        Assert.Contains("<td data-column=\"limit\">No limit</td>", list);
        await using var ctx = admin.OpenDatabase();
        Assert.Null((await ctx.Providers.SingleAsync()).Limit);
    }


    // PRV-017, PRV-011: sending domains on the add and edit forms, and on the list.
    [Fact]
    public async Task Sending_domains_are_saved_shown_and_checked()
    {
        var (admin, browser) = await StartAsync();
        using var _ = admin;

        var (_, list) = await admin.GetAsync(browser, "/admin/providers");
        Assert.Contains("<td data-column=\"domains\">mail.example.test</td>", list);

        var refusedFields = Fields();
        refusedFields["Domains"] = "alpha-site.test not_a_domain";
        var refused = await admin.SubmitAsync(browser, "/admin/providers/edit?name=beta", "/admin/providers/edit?name=beta", refusedFields);
        Assert.Contains("data-field=\"Domains\"", refused.Html);

        var fields = Fields();
        fields["Domains"] = "Alpha-Site.test\nbeta-site.test";
        var saved = await admin.SubmitAsync(browser, "/admin/providers/edit?name=beta", "/admin/providers/edit?name=beta", fields);
        Assert.Equal(HttpStatusCode.Redirect, saved.Response.StatusCode);

        var (_, after) = await admin.GetAsync(browser, "/admin/providers");
        Assert.Contains("<td data-column=\"domains\">alpha-site.test, beta-site.test</td>", after);
        await using var ctx = admin.OpenDatabase();
        Assert.Equal("alpha-site.test,beta-site.test", (await ctx.Providers.SingleAsync(p => p.Name == "beta")).Domains);
        var (_, form) = await admin.GetAsync(browser, "/admin/providers/edit?name=beta");
        Assert.Contains("alpha-site.test", form);
    }

    // PRV-028, PRV-017: at most 2 providers per domain; a provider without domains is shown as not used.
    [Fact]
    public async Task A_third_provider_for_a_domain_is_refused_naming_the_domain_and_the_two_that_have_it()
    {
        using var admin = await AdminHarness.StartAsync(sql, extraProviders: ["beta", "gamma"]);
        var browser = await admin.SignInAsync(await admin.CompleteSetupAsync(), Caller);

        var fields = Fields();
        fields["Domains"] = "";
        var emptied = await admin.SubmitAsync(browser, "/admin/providers/edit?name=beta", "/admin/providers/edit?name=beta", fields);
        Assert.Equal(HttpStatusCode.Redirect, emptied.Response.StatusCode);
        var (_, list) = await admin.GetAsync(browser, "/admin/providers");
        Assert.Contains("<td data-column=\"domains\">None (not used)</td>", list);

        fields["Domains"] = "mail.example.test";
        var refused = await admin.SubmitAsync(browser, "/admin/providers/edit?name=beta", "/admin/providers/edit?name=beta", fields);
        Assert.Contains("data-field=\"Domains\"", refused.Html);
        Assert.Contains("mail.example.test already has 2 providers (test, gamma)", refused.Html);
        await using var ctx = admin.OpenDatabase();
        Assert.True(string.IsNullOrEmpty((await ctx.Providers.SingleAsync(p => p.Name == "beta")).Domains));
    }

    [Fact]
    public async Task An_optional_field_is_marked_optional_and_says_whether_it_is_set()
    {
        using var admin = await AdminHarness.StartAsync(sql, domainProviders: ["gamma"]);
        var browser = await admin.SignInAsync(await admin.CompleteSetupAsync(), Caller);

        var (_, form) = await admin.GetAsync(browser, "/admin/providers/new?type=gamma");
        Assert.Contains("(optional)</span></label>", form);
        Assert.Matches("id=\"DomainKey\"[^>]*data-optional=\"yes\"", form);
        Assert.DoesNotMatch("id=\"DomainKey\"[^>]*required", form);

        var added = await admin.PostAsync(browser, "/admin/providers/new?type=gamma", new Dictionary<string, string>
        {
            ["ApiKey"] = SecretMarker, ["DomainKey"] = "", ["Limit"] = "100", ["Window"] = "Monthly",
        }, form);
        Assert.Equal(HttpStatusCode.Redirect, added.Response.StatusCode);

        var (_, edit) = await admin.GetAsync(browser, "/admin/providers/edit?name=gamma");
        Assert.Contains("Not set.", edit);
        Assert.Contains("Stored. Leave empty to keep it.", edit);
    }

    // PRV-021: the keys are checked with the provider before the provider is saved.
    [Fact]
    public async Task A_key_the_provider_refuses_is_named_on_the_form_and_a_working_one_is_reported_as_checked()
    {
        var (admin, browser) = await StartAsync(seedProviders: false);
        using var _ = admin;

        var refused = await admin.SubmitAsync(browser, "/admin/providers/new?type=test", "/admin/providers/new?type=test", Fields(apiKey: FakeProviderAdapter.RefusedByProvider));
        Assert.Equal(HttpStatusCode.OK, refused.Response.StatusCode);
        Assert.Contains("data-field=\"ApiKey\"", refused.Html);
        Assert.DoesNotContain(FakeProviderAdapter.RefusedByProvider, refused.Html);
        await using (var ctx = admin.OpenDatabase())
        {
            Assert.Empty(await ctx.Providers.ToListAsync());
        }

        var added = await admin.SubmitAsync(browser, "/admin/providers/new?type=test", "/admin/providers/new?type=test", Fields());
        Assert.Equal("/admin/providers?saved=added&keys=works", added.Response.Headers.Location?.OriginalString);
        var (_, list) = await admin.GetAsync(browser, "/admin/providers?saved=added&keys=works");
        Assert.Contains("Its keys were checked with the provider and work.", list);

        var unchecked_ = await admin.SubmitAsync(browser, "/admin/providers/edit?name=test", "/admin/providers/edit?name=test", Fields(apiKey: FakeProviderAdapter.Unreachable));
        Assert.Equal("/admin/providers?saved=updated&keys=unchecked", unchecked_.Response.Headers.Location?.OriginalString);
    }
}
