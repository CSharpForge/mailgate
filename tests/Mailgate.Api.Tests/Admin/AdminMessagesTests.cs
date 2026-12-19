using Mailgate.Api.Tests.Data;
using System.Net;
using System.Text.RegularExpressions;
using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>ADM-020 to ADM-022, ADM-024, ADM-042, ADM-075, ADM-076: the message log page.</summary>
[Collection(SqlServerCollection.Name)]
public partial class AdminMessagesTests(SqlServerFixture sql)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static QueuedMessage Message(string site, string to, DateTimeOffset created, string subject = "Reset your password") =>
        QueuedMessage.Create(site, new OutgoingEmail(to, "Name", null, subject, "<p>secret html body</p>", "secret text body"), created);

    private async Task<(AdminHarness Admin, HttpClient Browser)> StartAsync(params QueuedMessage[] messages)
    {
        var admin = await AdminHarness.StartAsync(sql);
        var owner = await admin.CompleteSetupAsync();
        var browser = await admin.SignInAsync(owner, "10.0.0.5");
        await using var ctx = admin.OpenDatabase();
        ctx.Messages.AddRange(messages);
        await ctx.SaveChangesAsync();
        return (admin, browser);
    }

    private static List<string> RowIds(string html) => RowRegex().Matches(html).Select(m => m.Groups[1].Value).ToList();

    [GeneratedRegex("<tr data-message=\"([0-9a-f-]{36})\"")]
    private static partial Regex RowRegex();

    [Fact]
    public async Task The_page_needs_a_signed_in_owner()
    {
        using var admin = await AdminHarness.StartAsync(sql);
        var browser = admin.NewBrowser("10.0.0.5");

        var response = await browser.GetAsync("/admin/messages");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/signin", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Lists_messages_newest_first_with_every_field_and_a_masked_recipient()
    {
        var sent = Message("site-a", "alice@example.test", T0);
        sent.MarkSent("brevo", T0.AddSeconds(5), "pm-1");
        sent.ApplyDelivery(DeliveryState.SoftBounced, "mailbox full", T0.AddMinutes(1));
        var failed = Message("site-b", "bob@example.test", T0.AddHours(1));
        failed.MarkFailed(5, "provider said no", T0);
        var (admin, browser) = await StartAsync(sent, failed);
        using var _ = admin;

        var (response, html) = await admin.GetAsync(browser, "/admin/messages");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([failed.Id.ToString(), sent.Id.ToString()], RowIds(html));
        foreach (var expected in new[] { "site-a", "site-b", "a***@example.test", "b***@example.test", "Sent", "Failed", "brevo", "SoftBounced", "mailbox full", "provider said no", "2026-12-01 12:00", "2026-12-01 12:00:05" })
        {
            Assert.Contains(expected, html);
        }
    }

    [Fact]
    public async Task Never_shows_a_subject_a_body_or_a_full_address()
    {
        var (admin, browser) = await StartAsync(Message("site-a", "alice@example.test", T0));
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/messages");

        Assert.DoesNotContain("Reset your password", html);
        Assert.DoesNotContain("secret", html);
        Assert.DoesNotContain("alice@", html);
        Assert.DoesNotContain("alice", html);
    }

    [Fact]
    public async Task Text_stored_in_a_message_is_encoded_in_the_page()
    {
        var message = Message("site-a", "alice@example.test", T0);
        message.MarkFailed(1, "<script>alert('x')</script>", T0);
        var (admin, browser) = await StartAsync(message);
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/messages");

        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public async Task Filters_by_site_status_delivery_and_dates()
    {
        var a1 = Message("site-a", "a1@example.test", T0);
        var a2 = Message("site-a", "a2@example.test", T0.AddDays(2));
        var b1 = Message("site-b", "b1@example.test", T0.AddDays(2));
        a1.MarkSent("brevo", T0);
        a2.MarkSent("brevo", T0);
        a2.ApplyDelivery(DeliveryState.Delivered, null, T0);
        b1.MarkFailed(3, "x", T0);
        var (admin, browser) = await StartAsync(a1, a2, b1);
        using var _ = admin;

        async Task<List<string>> Ids(string query) => RowIds((await admin.GetAsync(browser, "/admin/messages" + query)).Html).Order().ToList();
        List<string> Expect(params QueuedMessage[] m) => m.Select(x => x.Id.ToString()).Order().ToList();

        Assert.Equal(Expect(a1, a2), await Ids("?site=site-a"));
        Assert.Equal(Expect(b1), await Ids("?status=Failed"));
        Assert.Equal(Expect(a2), await Ids("?delivery=Delivered"));
        Assert.Equal(Expect(a2, b1), await Ids("?from=2026-12-03"));
        Assert.Equal(Expect(a1), await Ids("?to=2026-12-02"));
        Assert.Equal(Expect(a1, a2, b1), await Ids("?from=2026-12-01&to=2026-12-03"));
        Assert.Equal(Expect(a2), await Ids("?site=site-a&status=Sent&from=2026-12-03&to=2026-12-03"));
    }

    [Theory]
    [InlineData("status=Nonsense", "status")]
    [InlineData("delivery=Nonsense", "delivery")]
    [InlineData("from=yesterday", "from")]
    [InlineData("to=2026-13-45", "to")]
    [InlineData("tests=maybe", "tests")]
    public async Task A_filter_value_that_means_nothing_is_named_and_not_applied(string query, string field)
    {
        var (admin, browser) = await StartAsync(Message("site-a", "a@example.test", T0));
        using var _ = admin;

        var (response, html) = await admin.GetAsync(browser, "/admin/messages?" + query);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains($"data-field=\"{field}\"", html);
        Assert.Single(RowIds(html));
    }

    [Fact]
    public async Task A_complete_address_finds_its_messages()
    {
        var mine = Message("site-a", "Person@Example.test", T0);
        var other = Message("site-a", "person2@example.test", T0.AddMinutes(1));
        var (admin, browser) = await StartAsync(mine, other);
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/messages?recipient=%20PERSON@example.test%20");

        Assert.Equal([mine.Id.ToString()], RowIds(html));
        Assert.DoesNotContain("data-field=\"recipient\"", html);
    }

    [Theory]
    [InlineData("person")]
    [InlineData("person@")]
    [InlineData("@example.test")]
    [InlineData("pers%")]
    [InlineData("person@example.test, other@example.test")]
    public async Task A_part_of_an_address_lists_nothing_and_asks_for_the_complete_address(string text)
    {
        var (admin, browser) = await StartAsync(Message("site-a", "person@example.test", T0));
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/messages?recipient=" + Uri.EscapeDataString(text));

        Assert.Empty(RowIds(html));
        Assert.Contains("data-field=\"recipient\"", html);
    }

    [Fact]
    public async Task A_wildcard_in_something_that_looks_like_an_address_is_just_a_character_and_matches_nothing()
    {
        var (admin, browser) = await StartAsync(Message("site-a", "person@example.test", T0));
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/messages?recipient=" + Uri.EscapeDataString("pers*@example.test"));

        Assert.Empty(RowIds(html));
    }

    [Fact]
    public async Task Pages_hold_fifty_messages_and_the_links_keep_the_filters()
    {
        var messages = Enumerable.Range(0, 55).Select(i => Message("site-a", $"u{i}@example.test", T0.AddMinutes(i))).ToArray();
        var (admin, browser) = await StartAsync(messages);
        using var _ = admin;

        var (_, first) = await admin.GetAsync(browser, "/admin/messages?site=site-a");
        var (_, second) = await admin.GetAsync(browser, "/admin/messages?site=site-a&p=2");

        Assert.Equal(50, RowIds(first).Count);
        Assert.Equal(5, RowIds(second).Count);
        Assert.Contains("p=2", first);
        Assert.Contains("site=site-a", first);
        Assert.DoesNotContain("p=3", first);
        Assert.Contains("p=1", second);
        Assert.Empty(RowIds(first).Intersect(RowIds(second)));
    }

    [Theory]
    [InlineData("p=0")]
    [InlineData("p=-4")]
    [InlineData("p=banana")]
    [InlineData("p=99999999999")]
    public async Task A_page_number_that_makes_no_sense_never_breaks_the_page(string query)
    {
        var (admin, browser) = await StartAsync(Message("site-a", "a@example.test", T0));
        using var _ = admin;

        var (response, _) = await admin.GetAsync(browser, "/admin/messages?" + query);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_plain_post_without_an_action_is_refused()
    {
        var (admin, browser) = await StartAsync(Message("site-a", "a@example.test", T0));
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/messages");
        var post = await admin.PostAsync(browser, "/admin/messages", new Dictionary<string, string>(), html);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.Response.StatusCode);
        Assert.Single(Regex.Matches(html, "<form method=\"post\""));
    }

    [Fact]
    public async Task Tags_test_messages_and_shows_only_them_or_hides_them()
    {
        // ADM-021, PRV-025
        var email = new OutgoingEmail("owner@example.test", "Name", null, "mailgate test through Brevo", null, "Hi", "support@example.test");
        var test = QueuedMessage.CreateTest("site-a", email, "brevo", SendResult.Sent("<x@brevo>"), T0);
        var ordinary = Message("site-a", "a@example.test", T0.AddMinutes(1));
        var (admin, browser) = await StartAsync(test, ordinary);
        using var _ = admin;

        var (_, all) = await admin.GetAsync(browser, "/admin/messages");
        var (_, only) = await admin.GetAsync(browser, "/admin/messages?tests=only");
        var (_, hidden) = await admin.GetAsync(browser, "/admin/messages?tests=hide");

        Assert.Equal(2, RowIds(all).Count);
        Assert.Single(Regex.Matches(all, "data-tag=\"test\""));
        Assert.Equal([test.Id.ToString()], RowIds(only));
        Assert.Equal([ordinary.Id.ToString()], RowIds(hidden));
    }

    // ADM-077
    [Fact]
    public async Task Counts_more_recipients_and_files_without_showing_their_addresses_or_names()
    {
        var message = QueuedMessage.Create(
            "site-a",
            new OutgoingEmail("alice@example.test", "Name", null, "S", null, "t", null,
                [new Recipient("bobby@example.test", RecipientKind.Cc), new Recipient("carol@example.test", RecipientKind.Bcc)],
                [new EmailAttachment("payslip-march.pdf", "application/pdf", [1])]),
            T0);
        var (admin, browser) = await StartAsync();
        using var _ = admin;
        await new Mailgate.Infrastructure.Queue.SqlMessageStore(admin.OpenDatabaseFactory(), TimeSpan.FromMinutes(5)).EnqueueAsync(message);

        var (_, html) = await admin.GetAsync(browser, "/admin/messages");

        Assert.Contains("data-recipients=\"3\"", html);
        Assert.Contains("and 2 more recipients", html);
        Assert.Contains("data-attachments=\"1\"", html);
        Assert.DoesNotContain("bobby", html);
        Assert.DoesNotContain("carol", html);
        Assert.DoesNotContain("payslip", html);
    }

    private static QueuedMessage FailedMessage(string site, DateTimeOffset created)
    {
        var message = Message(site, "a@example.test", created);
        message.MarkFailed(5, "Fake: timeout", created.AddMinutes(30));
        return message;
    }

    [Fact]
    public async Task A_failed_message_can_be_sent_again_and_the_list_keeps_its_filters()
    {
        var failed = FailedMessage("site-a", T0);
        var erased = FailedMessage("site-a", T0.AddMinutes(1));
        erased.EraseContent();
        var sent = Message("site-a", "b@example.test", T0.AddMinutes(2));
        sent.MarkSent("test", T0.AddMinutes(3));
        var (admin, browser) = await StartAsync(failed, erased, sent);
        using var _ = admin;

        var (_, html) = await admin.GetAsync(browser, "/admin/messages?site=site-a");
        Assert.Single(Regex.Matches(html, "data-form=\"requeue\""));
        Assert.Contains("value=\"" + failed.Id + "\"", html);
        Assert.Contains("data-note=\"erased\"", html);

        var (response, _) = await admin.PostAsync(browser, "/admin/messages?handler=Requeue&site=site-a", new Dictionary<string, string> { ["Id"] = failed.Id.ToString() }, html);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/messages?site=site-a&requeued=1", response.Headers.Location?.OriginalString);
        var (_, after) = await admin.GetAsync(browser, response.Headers.Location!.OriginalString);
        Assert.Contains("data-result=\"requeued\"", after);
        await using var ctx = admin.OpenDatabase();
        var read = await ctx.Messages.AsNoTracking().SingleAsync(m => m.Id == failed.Id);
        Assert.Equal((MessageStatus.Queued, 0), (read.Status, read.Attempts));
        var audit = await ctx.AuditEntries.SingleAsync(a => a.Action == "message.requeued");
        Assert.Equal((failed.Id.ToString(), "10.0.0.5"), (audit.Target, audit.Address));
    }

    [Fact]
    public async Task A_message_that_cannot_be_sent_again_changes_nothing_and_says_so()
    {
        var erased = FailedMessage("site-a", T0);
        erased.EraseContent();
        var (admin, browser) = await StartAsync(erased);
        using var _ = admin;
        var (_, html) = await admin.GetAsync(browser, "/admin/messages");

        var (response, _) = await admin.PostAsync(browser, "/admin/messages?handler=Requeue", new Dictionary<string, string> { ["Id"] = erased.Id.ToString() }, html);
        var (_, after) = await admin.GetAsync(browser, response.Headers.Location!.OriginalString);

        Assert.Contains("data-result=\"not-requeued\"", after);
        await using var ctx = admin.OpenDatabase();
        Assert.Equal(MessageStatus.Failed, (await ctx.Messages.AsNoTracking().SingleAsync()).Status);
        Assert.False(await ctx.AuditEntries.AnyAsync(a => a.Action.StartsWith("message.")));
    }

    [Fact]
    public async Task All_failed_messages_matching_the_filters_can_be_sent_again_with_the_confirmation()
    {
        var a1 = FailedMessage("site-a", T0);
        var a2 = FailedMessage("site-a", T0.AddMinutes(1));
        var b1 = FailedMessage("site-b", T0);
        var (admin, browser) = await StartAsync(a1, a2, b1);
        using var _ = admin;

        var (_, unfiltered) = await admin.GetAsync(browser, "/admin/messages?site=site-a");
        var (_, html) = await admin.GetAsync(browser, "/admin/messages?site=site-a&status=Failed");
        Assert.DoesNotContain("data-form=\"requeue-all\"", unfiltered);
        Assert.Contains("data-form=\"requeue-all\"", html);

        var (refused, _) = await admin.PostAsync(browser, "/admin/messages?handler=RequeueAll&site=site-a&status=Failed", new Dictionary<string, string>(), html);
        Assert.Equal("/admin/messages?site=site-a&status=Failed&requeued=unconfirmed", refused.Headers.Location?.OriginalString);

        var (done, _) = await admin.PostAsync(browser, "/admin/messages?handler=RequeueAll&site=site-a&status=Failed", new Dictionary<string, string> { ["Confirm"] = "yes" }, html);
        Assert.Equal("/admin/messages?site=site-a&status=Failed&requeued=2", done.Headers.Location?.OriginalString);
        var (_, after) = await admin.GetAsync(browser, done.Headers.Location!.OriginalString);
        Assert.Contains("2 messages are back in the queue", after);

        await using var ctx = admin.OpenDatabase();
        var statuses = await ctx.Messages.AsNoTracking().ToDictionaryAsync(m => m.Id, m => m.Status);
        Assert.Equal(MessageStatus.Queued, statuses[a1.Id]);
        Assert.Equal(MessageStatus.Queued, statuses[a2.Id]);
        Assert.Equal(MessageStatus.Failed, statuses[b1.Id]);
        var audit = await ctx.AuditEntries.SingleAsync(a => a.Action == "message.requeued-bulk");
        Assert.Equal("2", audit.Target);
    }

    [Fact]
    public async Task Sending_all_again_with_a_filter_that_means_nothing_sends_nothing()
    {
        var a1 = FailedMessage("site-a", T0);
        var (admin, browser) = await StartAsync(a1);
        using var _ = admin;
        var (_, html) = await admin.GetAsync(browser, "/admin/messages?status=Failed");

        var (response, _) = await admin.PostAsync(browser, "/admin/messages?handler=RequeueAll&status=Failed&from=yesterday", new Dictionary<string, string> { ["Confirm"] = "yes" }, html);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        await using var ctx = admin.OpenDatabase();
        Assert.Equal(MessageStatus.Failed, (await ctx.Messages.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Sending_again_needs_the_antiforgery_token()
    {
        var failed = FailedMessage("site-a", T0);
        var (admin, browser) = await StartAsync(failed);
        using var _ = admin;
        var (_, html) = await admin.GetAsync(browser, "/admin/messages");

        var (response, _) = await admin.PostAsync(browser, "/admin/messages?handler=Requeue", new Dictionary<string, string> { ["Id"] = failed.Id.ToString() }, html, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var ctx = admin.OpenDatabase();
        Assert.Equal(MessageStatus.Failed, (await ctx.Messages.AsNoTracking().SingleAsync()).Status);
    }
}
