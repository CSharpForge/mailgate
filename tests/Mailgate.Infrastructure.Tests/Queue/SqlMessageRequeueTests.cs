using Mailgate.Core.Admin;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Admin;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Tests.Queue;

/// <summary>QUE-031 and QUE-032 against a real SQL Server.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlMessageRequeueTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = T0.AddHours(4);

    private static QueuedMessage Failed(string site = "shop", DateTimeOffset? created = null, string to = "a@example.test")
    {
        var message = QueuedMessage.Create(site, new OutgoingEmail(to, "Shop", null, "Your order", "<p>Hi</p>", "Hi", "hello@shop.example"), created ?? T0, idempotencyKey: Guid.NewGuid().ToString("N"));
        message.MarkFailed(5, "Brevo: timeout", (created ?? T0).AddMinutes(30));
        return message;
    }

    private async Task<(TestDatabase Db, SqlMessageRequeue Requeue)> CreateAsync(params QueuedMessage[] messages)
    {
        var db = await fixture.CreateDatabaseAsync();
        await using var ctx = db.CreateDbContext();
        ctx.Messages.AddRange(messages);
        await ctx.SaveChangesAsync();
        return (db, new SqlMessageRequeue(db));
    }

    private static async Task<QueuedMessage> ReadAsync(TestDatabase db, Guid id)
    {
        await using var ctx = db.CreateDbContext();
        return await ctx.Messages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    [Fact]
    public async Task A_failed_message_goes_back_due_at_once_keeping_its_content_and_key()
    {
        var failed = Failed();
        var (db, requeue) = await CreateAsync(failed);

        Assert.True(await requeue.RequeueAsync(failed.Id, Now));

        var read = await ReadAsync(db, failed.Id);
        Assert.Equal((MessageStatus.Queued, 0, Now, (DateTimeOffset?)null, (string?)null, QueuedMessage.RequeuedNote),
            (read.Status, read.Attempts, read.NextAttemptAt, read.FinishedAt, read.Provider, read.LastError));
        Assert.Equal(failed.Email, read.Email);
        Assert.Equal(failed.IdempotencyKey, read.IdempotencyKey);
    }

    [Fact]
    public async Task A_message_goes_back_only_once_and_the_worker_can_then_take_it()
    {
        var failed = Failed();
        var (db, requeue) = await CreateAsync(failed);

        var first = await requeue.RequeueAsync(failed.Id, Now);
        var second = await requeue.RequeueAsync(failed.Id, Now);

        Assert.True(first);
        Assert.False(second);
        var store = new Mailgate.Infrastructure.Queue.SqlMessageStore(db, TimeSpan.FromMinutes(5));
        Assert.Equal(failed.Id, (await store.ClaimNextAsync(Now))?.Id);
    }

    [Fact]
    public async Task Erased_tests_other_states_and_unknown_ids_are_left_alone()
    {
        var erased = Failed();
        erased.EraseContent();
        var test = QueuedMessage.CreateTest("shop", new OutgoingEmail("a@example.test", "Shop", null, "mailgate test through Brevo", null, "Hi", "hello@shop.example"), "brevo", SendResult.PermanentFailure("no"), T0);
        var sent = QueuedMessage.Create("shop", new OutgoingEmail("a@example.test", "Shop", null, "S", null, "Hi"), T0);
        sent.MarkSent("brevo", T0);
        var (db, requeue) = await CreateAsync(erased, test, sent);

        Assert.False(await requeue.RequeueAsync(erased.Id, Now));
        Assert.False(await requeue.RequeueAsync(test.Id, Now));
        Assert.False(await requeue.RequeueAsync(sent.Id, Now));
        Assert.False(await requeue.RequeueAsync(Guid.NewGuid(), Now));
        Assert.Equal(0, await requeue.RequeueFailedAsync(new MessageLogQuery(), 500, Now));

        Assert.Equal(MessageStatus.Failed, (await ReadAsync(db, erased.Id)).Status);
        Assert.Equal(MessageStatus.Failed, (await ReadAsync(db, test.Id)).Status);
        Assert.Equal(MessageStatus.Sent, (await ReadAsync(db, sent.Id)).Status);
    }

    [Fact]
    public async Task Many_go_back_by_the_filters_oldest_first_and_at_most_the_number_given()
    {
        var oldest = Failed(created: T0);
        var middle = Failed(created: T0.AddMinutes(1));
        var newest = Failed(created: T0.AddMinutes(2));
        var otherSite = Failed(site: "blog", created: T0);
        var (db, requeue) = await CreateAsync(newest, otherSite, middle, oldest);

        var count = await requeue.RequeueFailedAsync(new MessageLogQuery(SiteId: "shop", Status: MessageStatus.Failed), 2, Now);

        Assert.Equal(2, count);
        Assert.Equal(MessageStatus.Queued, (await ReadAsync(db, oldest.Id)).Status);
        Assert.Equal(MessageStatus.Queued, (await ReadAsync(db, middle.Id)).Status);
        Assert.Equal(MessageStatus.Failed, (await ReadAsync(db, newest.Id)).Status);
        Assert.Equal(MessageStatus.Failed, (await ReadAsync(db, otherSite.Id)).Status);
    }

    [Fact]
    public async Task The_recipient_and_date_filters_apply_too()
    {
        var mine = Failed(to: "me@example.test", created: T0);
        var someoneElse = Failed(to: "you@example.test", created: T0);
        var tooOld = Failed(to: "me@example.test", created: T0.AddDays(-3));
        var (db, requeue) = await CreateAsync(mine, someoneElse, tooOld);

        var count = await requeue.RequeueFailedAsync(new MessageLogQuery(CreatedFrom: T0.AddDays(-1), Recipient: "me@example.test"), 500, Now);

        Assert.Equal(1, count);
        Assert.Equal(MessageStatus.Queued, (await ReadAsync(db, mine.Id)).Status);
        Assert.Equal(MessageStatus.Failed, (await ReadAsync(db, someoneElse.Id)).Status);
        Assert.Equal(MessageStatus.Failed, (await ReadAsync(db, tooOld.Id)).Status);
    }
}
