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
}
