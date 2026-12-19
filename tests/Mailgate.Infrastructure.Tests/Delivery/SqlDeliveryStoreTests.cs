using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Delivery;
using Mailgate.Infrastructure.Queue;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Tests.Delivery;

[Collection(SqlServerCollection.Name)]
public class SqlDeliveryStoreTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private async Task<(TestDatabase Db, SqlDeliveryStore Deliveries, QueuedMessage Message)> SentMessageAsync(string provider = "brevo", string providerId = "pid-1")
    {
        var db = await fixture.CreateDatabaseAsync();
        var queue = new SqlMessageStore(db, TimeSpan.FromMinutes(5));
        var message = QueuedMessage.Create("site-a", new OutgoingEmail("user@example.test", "Site A", null, "Hi", null, "Hi"), Now);
        await queue.EnqueueAsync(message);
        await queue.MarkSentAsync(message.Id, provider, Now, providerId);
        return (db, new SqlDeliveryStore(db), message);
    }

    private static async Task<QueuedMessage> ReadAsync(TestDatabase db, Guid id)
    {
        await using var ctx = db.CreateDbContext();
        return await ctx.Messages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    [Fact]
    public async Task Applies_a_state_to_the_message_found_by_provider_and_provider_message_id()
    {
        var (db, deliveries, message) = await SentMessageAsync();

        var result = await deliveries.ApplyAsync("brevo", "pid-1", DeliveryState.Delivered, "250 OK", Now.AddMinutes(1));

        Assert.Equal(DeliveryApplyResult.Applied, result);
        var read = await ReadAsync(db, message.Id);
        Assert.Equal(DeliveryState.Delivered, read.Delivery);
        Assert.Equal("250 OK", read.DeliveryDetail);
        Assert.Equal(Now.AddMinutes(1), read.DeliveryUpdatedAt);
    }

    [Fact]
    public async Task Reports_not_found_for_an_unknown_id_or_the_same_id_at_another_provider()
    {
        var (_, deliveries, _) = await SentMessageAsync();

        Assert.Equal(DeliveryApplyResult.NotFound, await deliveries.ApplyAsync("brevo", "other", DeliveryState.Delivered, null, Now));
        Assert.Equal(DeliveryApplyResult.NotFound, await deliveries.ApplyAsync("resend", "pid-1", DeliveryState.Delivered, null, Now));
    }

    [Fact]
    public async Task Never_lowers_a_state_even_when_events_arrive_out_of_order()
    {
        var (db, deliveries, message) = await SentMessageAsync();
        await deliveries.ApplyAsync("brevo", "pid-1", DeliveryState.HardBounced, "no such mailbox", Now);

        var late = await deliveries.ApplyAsync("brevo", "pid-1", DeliveryState.Delivered, "250 OK", Now.AddMinutes(1));

        Assert.Equal(DeliveryApplyResult.Ignored, late);
        Assert.Equal(DeliveryState.HardBounced, (await ReadAsync(db, message.Id)).Delivery);
    }

    [Fact]
    public async Task Repeating_the_same_event_is_harmless()
    {
        var (db, deliveries, message) = await SentMessageAsync();

        await deliveries.ApplyAsync("brevo", "pid-1", DeliveryState.Delivered, "250 OK", Now);
        var again = await deliveries.ApplyAsync("brevo", "pid-1", DeliveryState.Delivered, "250 OK", Now);

        Assert.Equal(DeliveryApplyResult.Applied, again);
        Assert.Equal(DeliveryState.Delivered, (await ReadAsync(db, message.Id)).Delivery);
    }

    [Fact]
    public async Task Events_applied_at_the_same_time_end_on_the_highest_state()
    {
        var (db, deliveries, message) = await SentMessageAsync();
        var states = new[] { DeliveryState.Deferred, DeliveryState.SoftBounced, DeliveryState.Delivered, DeliveryState.Complained, DeliveryState.Delivered, DeliveryState.Deferred };

        await Task.WhenAll(states.Select(s => Task.Run(() => deliveries.ApplyAsync("brevo", "pid-1", s, null, Now))));

        Assert.Equal(DeliveryState.Complained, (await ReadAsync(db, message.Id)).Delivery);
    }

    private static QueuedMessage ManyRecipients(DateTimeOffset now) => QueuedMessage.Create(
        "site-a",
        new OutgoingEmail(
            "user@example.test",
            "Site A",
            null,
            "Hi",
            null,
            "Hi",
            "from@site-a.test",
            [new Recipient("two@example.test", RecipientKind.To), new Recipient("copy@example.test", RecipientKind.Cc), new Recipient("hidden@example.test", RecipientKind.Bcc)],
            [new EmailAttachment("a.pdf", "application/pdf", [1, 2, 3]), new EmailAttachment("b.csv", "text/csv", [4])]),
        now);

    private async Task<(TestDatabase Db, SqlDeliveryStore Deliveries, SqlMessageStore Queue, QueuedMessage Message)> ManySentAsync(IReadOnlyDictionary<string, string>? ids = null)
    {
        var db = await fixture.CreateDatabaseAsync();
        var queue = new SqlMessageStore(db, TimeSpan.FromMinutes(5));
        var message = ManyRecipients(Now);
        await queue.EnqueueAsync(message);
        await queue.MarkSentAsync(message.Id, "mailjet", Now, "m1", ids);
        return (db, new SqlDeliveryStore(db), queue, message);
    }

    // DLV-009
    [Fact]
    public async Task A_report_naming_a_recipient_changes_that_recipient_and_raises_the_message()
    {
        var (_, deliveries, queue, message) = await ManySentAsync();

        Assert.Equal(DeliveryApplyResult.Applied, await deliveries.ApplyAsync("mailjet", "m1", "COPY@example.test", DeliveryState.HardBounced, "gone", Now));
        Assert.Equal(DeliveryApplyResult.Applied, await deliveries.ApplyAsync("mailjet", "m1", "user@example.test", DeliveryState.Delivered, null, Now));

        var read = (await queue.GetAsync(message.Id))!;
        Assert.Equal([DeliveryState.Delivered, null, DeliveryState.HardBounced, null], read.Recipients.Select(r => r.Delivery));
        Assert.Equal("gone", read.Recipients[2].DeliveryDetail);
        Assert.Equal(DeliveryState.HardBounced, read.Delivery);
    }

    [Fact]
    public async Task A_recipients_own_id_finds_the_message_and_only_that_recipient()
    {
        var (_, deliveries, queue, message) = await ManySentAsync(new Dictionary<string, string> { ["two@example.test"] = "m2", ["hidden@example.test"] = "m4" });

        Assert.Equal(DeliveryApplyResult.Applied, await deliveries.ApplyAsync("mailjet", "<m4>", null, DeliveryState.Delivered, null, Now));
        Assert.Equal(DeliveryApplyResult.NotFound, await deliveries.ApplyAsync("brevo", "m4", null, DeliveryState.Delivered, null, Now));

        var read = (await queue.GetAsync(message.Id))!;
        Assert.Equal([null, null, null, DeliveryState.Delivered], read.Recipients.Select(r => r.Delivery));
        Assert.Equal(DeliveryState.Delivered, read.Delivery);
    }

    [Fact]
    public async Task A_report_naming_no_recipient_of_the_message_goes_to_every_recipient_the_id_covers()
    {
        var (_, deliveries, queue, message) = await ManySentAsync();

        await deliveries.ApplyAsync("mailjet", "m1", "stranger@example.test", DeliveryState.Deferred, null, Now);

        Assert.All((await queue.GetAsync(message.Id))!.Recipients, r => Assert.Equal(DeliveryState.Deferred, r.Delivery));

        // A lower state than every recipient's and the message's changes nothing (DLV-006).
        await deliveries.ApplyAsync("mailjet", "m1", null, DeliveryState.Delivered, null, Now);
        Assert.Equal(DeliveryApplyResult.Ignored, await deliveries.ApplyAsync("mailjet", "m1", null, DeliveryState.Deferred, null, Now));
    }
}
