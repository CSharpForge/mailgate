using Mailgate.Core.Admin;
using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Admin;
using Mailgate.Infrastructure.Tests.Data;

namespace Mailgate.Infrastructure.Tests.Admin;

/// <summary>ADM-020 to ADM-022 and ADM-024 against a real SQL Server.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlMessageLogTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static QueuedMessage Message(string site, string to, DateTimeOffset created, string subject = "A subject") =>
        QueuedMessage.Create(site, new OutgoingEmail(to, "Name", null, subject, "<p>secret html body</p>", "secret text body"), created);

    private static async Task SaveAsync(TestDatabase db, params QueuedMessage[] messages)
    {
        await using var ctx = db.CreateDbContext();
        ctx.Messages.AddRange(messages);
        await ctx.SaveChangesAsync();
    }

    private async Task<(TestDatabase Db, SqlMessageLog Log)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlMessageLog(db));
    }

    [Fact]
    public async Task An_empty_database_gives_an_empty_page()
    {
        var (_, log) = await CreateAsync();

        var page = await log.QueryAsync(new MessageLogQuery(), 0, 50);

        Assert.Empty(page.Entries);
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task Lists_newest_first_in_pages_and_says_how_many_there_are()
    {
        var (db, log) = await CreateAsync();
        var messages = Enumerable.Range(0, 5).Select(i => Message("site-a", $"user{i}@example.test", T0.AddMinutes(i))).ToArray();
        await SaveAsync(db, messages);

        var first = await log.QueryAsync(new MessageLogQuery(), 0, 2);
        var second = await log.QueryAsync(new MessageLogQuery(), 2, 2);
        var third = await log.QueryAsync(new MessageLogQuery(), 4, 2);

        Assert.Equal(5, first.Total);
        Assert.Equal([messages[4].Id, messages[3].Id], first.Entries.Select(e => e.Id).ToList());
        Assert.Equal([messages[2].Id, messages[1].Id], second.Entries.Select(e => e.Id).ToList());
        Assert.Equal([messages[0].Id], third.Entries.Select(e => e.Id).ToList());
    }

    [Fact]
    public async Task Each_entry_has_the_fields_of_ADM_020_and_a_masked_recipient()
    {
        var (db, log) = await CreateAsync();
        var sent = Message("site-a", "alice@example.test", T0);
        sent.MarkSent("brevo", T0.AddSeconds(5), "pm-1");
        sent.ApplyDelivery(DeliveryState.SoftBounced, "mailbox full", T0.AddMinutes(1));
        var failed = Message("site-b", "bob@example.test", T0.AddMinutes(1));
        failed.MarkFailed(5, "provider said no", T0);
        await SaveAsync(db, sent, failed);

        var page = await log.QueryAsync(new MessageLogQuery(), 0, 50);

        var a = page.Entries.Single(e => e.Id == sent.Id);
        Assert.Equal(
            ("site-a", "a***@example.test", MessageStatus.Sent, 0, "brevo", T0, T0.AddSeconds(5), DeliveryState.SoftBounced, "mailbox full", null),
            (a.SiteId, a.MaskedRecipient, a.Status, a.Attempts, a.Provider, a.CreatedAt, a.SentAt, a.Delivery, a.DeliveryDetail, a.LastError));
        var b = page.Entries.Single(e => e.Id == failed.Id);
        Assert.Equal(("site-b", "b***@example.test", MessageStatus.Failed, 5, "provider said no"), (b.SiteId, b.MaskedRecipient, b.Status, b.Attempts, b.LastError));
        Assert.Null(b.SentAt);
        Assert.Null(b.Delivery);
    }

    [Fact]
    public async Task Filters_by_site_status_delivery_and_date_range_and_they_combine()
    {
        var (db, log) = await CreateAsync();
        var a1 = Message("site-a", "a1@example.test", T0);
        var a2 = Message("site-a", "a2@example.test", T0.AddDays(2));
        var b1 = Message("site-b", "b1@example.test", T0.AddDays(2));
        a1.MarkSent("brevo", T0);
        a2.MarkSent("brevo", T0);
        a2.ApplyDelivery(DeliveryState.Delivered, null, T0);
        b1.MarkFailed(3, "x", T0);
        await SaveAsync(db, a1, a2, b1);

        async Task<List<Guid>> Ids(MessageLogQuery q) => (await log.QueryAsync(q, 0, 50)).Entries.Select(e => e.Id).Order().ToList();

        Assert.Equal(new[] { a1.Id, a2.Id }.Order().ToList(), await Ids(new(SiteId: "site-a")));
        Assert.Equal([b1.Id], await Ids(new(Status: MessageStatus.Failed)));
        Assert.Equal([a2.Id], await Ids(new(Delivery: DeliveryState.Delivered)));
        Assert.Equal(new[] { a2.Id, b1.Id }.Order().ToList(), await Ids(new(CreatedFrom: T0.AddDays(1))));
        Assert.Equal([a1.Id], await Ids(new(CreatedBefore: T0.AddDays(1))));
        Assert.Equal([a2.Id], await Ids(new(SiteId: "site-a", Status: MessageStatus.Sent, CreatedFrom: T0.AddDays(1), CreatedBefore: T0.AddDays(3))));
        Assert.Empty(await Ids(new(SiteId: "site-b", Status: MessageStatus.Sent)));
    }

    [Fact]
    public async Task The_total_counts_every_match_not_only_the_page()
    {
        var (db, log) = await CreateAsync();
        await SaveAsync(db, Enumerable.Range(0, 7).Select(i => Message("site-a", $"u{i}@example.test", T0.AddMinutes(i))).ToArray());

        var page = await log.QueryAsync(new MessageLogQuery(SiteId: "site-a"), 0, 3);

        Assert.Equal(3, page.Entries.Count);
        Assert.Equal(7, page.Total);
    }

    [Fact]
    public async Task A_complete_address_finds_its_messages_ignoring_case_and_nothing_else()
    {
        var (db, log) = await CreateAsync();
        var mine1 = Message("site-a", "Person@Example.test", T0);
        var mine2 = Message("site-b", "person@example.test", T0.AddMinutes(1));
        var other = Message("site-a", "person2@example.test", T0.AddMinutes(2));
        await SaveAsync(db, mine1, mine2, other);

        var page = await log.QueryAsync(new MessageLogQuery(Recipient: "PERSON@example.test"), 0, 50);

        Assert.Equal(new[] { mine1.Id, mine2.Id }.Order().ToList(), page.Entries.Select(e => e.Id).Order().ToList());
    }

    [Theory]
    [InlineData("person")]
    [InlineData("person@")]
    [InlineData("@example.test")]
    [InlineData("pers%")]
    [InlineData("%@example.test")]
    [InlineData("p_rson@example.test")]
    [InlineData("pers*@example.test")]
    public async Task A_part_of_an_address_or_a_wildcard_finds_nothing(string text)
    {
        var (db, log) = await CreateAsync();
        await SaveAsync(db, Message("site-a", "person@example.test", T0));

        var page = await log.QueryAsync(new MessageLogQuery(Recipient: text), 0, 50);

        Assert.Empty(page.Entries);
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task Nothing_the_log_returns_holds_the_subject_a_body_or_the_full_recipient()
    {
        var (db, log) = await CreateAsync();
        await SaveAsync(db, Message("site-a", "alice@example.test", T0, subject: "Reset your password"));

        var page = await log.QueryAsync(new MessageLogQuery(), 0, 50);

        var text = System.Text.Json.JsonSerializer.Serialize(page);
        Assert.DoesNotContain("Reset your password", text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("alice@", text);
        Assert.Contains("a***@example.test", text);
    }

    [Fact]
    public async Task Lists_only_tests_or_hides_them_and_tags_each_test()
    {
        // ADM-021, PRV-025
        var (db, log) = await CreateAsync();
        var email = new OutgoingEmail("owner@example.test", "Name", null, "mailgate test through Brevo", null, "Hi", "support@example.test");
        var test = QueuedMessage.CreateTest("site-a", email, "brevo", SendResult.Sent("<x@brevo>"), T0);
        var ordinary = Message("site-a", "user@example.test", T0.AddMinutes(1));
        await SaveAsync(db, test, ordinary);

        var all = await log.QueryAsync(new MessageLogQuery(), 0, 50);
        var only = await log.QueryAsync(new MessageLogQuery(Tests: true), 0, 50);
        var hidden = await log.QueryAsync(new MessageLogQuery(Tests: false), 0, 50);

        Assert.Equal(2, all.Total);
        Assert.True(all.Entries.Single(e => e.Id == test.Id).IsTest);
        Assert.False(all.Entries.Single(e => e.Id == ordinary.Id).IsTest);
        Assert.Equal([test.Id], only.Entries.Select(e => e.Id));
        Assert.Equal([ordinary.Id], hidden.Entries.Select(e => e.Id));
    }

    // ADM-077, ADM-078
    [Fact]
    public async Task Counts_recipients_and_files_and_finds_a_message_by_any_recipient()
    {
        var (db, log) = await CreateAsync();
        var store = new Mailgate.Infrastructure.Queue.SqlMessageStore(db, TimeSpan.FromMinutes(5));
        var many = QueuedMessage.Create(
            "site-a",
            new OutgoingEmail("first@example.test", "N", null, "S", null, "t", null,
                [new Recipient("Copy@example.test", RecipientKind.Cc), new Recipient("hidden@example.test", RecipientKind.Bcc)],
                [new EmailAttachment("a.pdf", "application/pdf", [1])]),
            T0);
        var single = Message("site-a", "other@example.test", T0.AddMinutes(1));
        await store.EnqueueAsync(many);
        await store.EnqueueAsync(single);

        var page = await log.QueryAsync(new MessageLogQuery(), 0, 10);
        var entry = page.Entries.Single(e => e.Id == many.Id);
        Assert.Equal((3, 1, "f***@example.test"), (entry.Recipients, entry.Attachments, entry.MaskedRecipient));
        Assert.Equal((1, 0), (page.Entries.Single(e => e.Id == single.Id).Recipients, page.Entries.Single(e => e.Id == single.Id).Attachments));

        Assert.Equal(many.Id, Assert.Single((await log.QueryAsync(new MessageLogQuery(Recipient: " COPY@example.test "), 0, 10)).Entries).Id);
        Assert.Equal(many.Id, Assert.Single((await log.QueryAsync(new MessageLogQuery(Recipient: "hidden@example.test"), 0, 10)).Entries).Id);
        Assert.Empty((await log.QueryAsync(new MessageLogQuery(Recipient: "copy@example"), 0, 10)).Entries);
    }
}
