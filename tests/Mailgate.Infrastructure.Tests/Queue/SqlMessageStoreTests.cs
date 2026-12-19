using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Queue;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Tests.Queue;

[Collection(SqlServerCollection.Name)]
public class SqlMessageStoreTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static QueuedMessage NewMessage(DateTimeOffset due, string subject = "Hello") =>
        QueuedMessage.Create(
            "site-a",
            new OutgoingEmail("user@example.test", "Site A", "reply@example.test", subject, "<p>Hi</p>", "Hi"),
            Now,
            due);

    private static async Task<QueuedMessage> ReadAsync(TestDatabase db, Guid id)
    {
        await using var ctx = db.CreateDbContext();
        return await ctx.Messages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private async Task<(TestDatabase Db, SqlMessageStore Store)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlMessageStore(db, Lease));
    }

    [Fact]
    public async Task An_enqueued_message_is_stored_with_all_its_fields_and_survives_a_restart()
    {
        var (db, store) = await CreateAsync();
        var message = NewMessage(Now);

        await store.EnqueueAsync(message);

        var read = await ReadAsync(db, message.Id); // a new context, as after a restart
        Assert.Equal("site-a", read.SiteId);
        Assert.Equal(MessageStatus.Queued, read.Status);
        Assert.Equal(0, read.Attempts);
        Assert.Equal(Now, read.CreatedAt);
        Assert.Equal(Now, read.NextAttemptAt);
        Assert.Equal(message.Email, read.Email);
    }

    [Fact]
    public async Task Claiming_returns_the_oldest_due_message_and_marks_it_sending()
    {
        var (db, store) = await CreateAsync();
        var older = NewMessage(Now.AddMinutes(-2), "older");
        var newer = NewMessage(Now.AddMinutes(-1), "newer");
        await store.EnqueueAsync(newer);
        await store.EnqueueAsync(older);

        var first = await store.ClaimNextAsync(Now);
        var second = await store.ClaimNextAsync(Now);
        var third = await store.ClaimNextAsync(Now);

        Assert.Equal(older.Id, first?.Id);
        Assert.Equal("older", first?.Email.Subject);
        Assert.Equal(MessageStatus.Sending, (await ReadAsync(db, older.Id)).Status);
        Assert.Equal(newer.Id, second?.Id);
        Assert.Null(third);
    }

    [Fact]
    public async Task Claiming_ignores_messages_that_are_not_yet_due()
    {
        var (_, store) = await CreateAsync();
        await store.EnqueueAsync(NewMessage(Now.AddMinutes(1)));

        Assert.Null(await store.ClaimNextAsync(Now));
        Assert.NotNull(await store.ClaimNextAsync(Now.AddMinutes(1)));
    }

    [Fact]
    public async Task Many_callers_claiming_at_once_never_get_the_same_message_and_none_is_lost()
    {
        var (_, store) = await CreateAsync();
        const int count = 20;
        for (var i = 0; i < count; i++)
        {
            await store.EnqueueAsync(NewMessage(Now, $"m{i}"));
        }

        // A caller may get nothing while others hold every due row; that is fine, it polls again.
        var burst = await Task.WhenAll(Enumerable.Range(0, count * 2).Select(_ => Task.Run(() => store.ClaimNextAsync(Now))));
        var ids = burst.Where(c => c is not null).Select(c => c!.Id).ToList();

        while (await store.ClaimNextAsync(Now) is { } rest)
        {
            ids.Add(rest.Id);
        }

        Assert.Equal(count, ids.Count);
        Assert.Equal(count, ids.Distinct().Count());
    }

    [Fact]
    public async Task A_message_stuck_in_sending_can_be_claimed_again_only_after_the_lease_expires()
    {
        var (_, store) = await CreateAsync();
        var message = NewMessage(Now);
        await store.EnqueueAsync(message);
        await store.ClaimNextAsync(Now); // the worker takes it, then crashes

        Assert.Null(await store.ClaimNextAsync(Now + Lease - TimeSpan.FromSeconds(1)));
        var reclaimed = await store.ClaimNextAsync(Now + Lease + TimeSpan.FromSeconds(1));

        Assert.Equal(message.Id, reclaimed?.Id);
    }

    [Fact]
    public async Task Marking_a_message_sent_is_saved()
    {
        var (db, store) = await CreateAsync();
        var message = NewMessage(Now);
        await store.EnqueueAsync(message);
        await store.ClaimNextAsync(Now);

        await store.MarkSentAsync(message.Id, "brevo", Now.AddSeconds(2));

        var read = await ReadAsync(db, message.Id);
        Assert.Equal(MessageStatus.Sent, read.Status);
        Assert.Equal("brevo", read.Provider);
        Assert.Equal(Now.AddSeconds(2), read.SentAt);
    }

    [Fact]
    public async Task Rescheduling_a_message_is_saved_and_makes_it_due_again_at_that_time()
    {
        var (db, store) = await CreateAsync();
        var message = NewMessage(Now);
        await store.EnqueueAsync(message);
        await store.ClaimNextAsync(Now);

        await store.RescheduleAsync(message.Id, Now.AddMinutes(2), 1, "timeout");

        var read = await ReadAsync(db, message.Id);
        Assert.Equal(MessageStatus.Queued, read.Status);
        Assert.Equal(1, read.Attempts);
        Assert.Equal(Now.AddMinutes(2), read.NextAttemptAt);
        Assert.Equal("timeout", read.LastError);
        Assert.Null(await store.ClaimNextAsync(Now.AddMinutes(1)));
        Assert.NotNull(await store.ClaimNextAsync(Now.AddMinutes(2)));
    }

    [Fact]
    public async Task Failing_a_message_is_saved()
    {
        var (db, store) = await CreateAsync();
        var message = NewMessage(Now);
        await store.EnqueueAsync(message);
        await store.ClaimNextAsync(Now);

        await store.MarkFailedAsync(message.Id, 3, "invalid recipient", Now);

        var read = await ReadAsync(db, message.Id);
        Assert.Equal(MessageStatus.Failed, read.Status);
        Assert.Equal(3, read.Attempts);
        Assert.Equal("invalid recipient", read.LastError);
        Assert.Null(await store.ClaimNextAsync(Now.AddDays(1)));
    }

    [Fact]
    public async Task Recording_an_outcome_for_an_unknown_message_fails()
    {
        var (_, store) = await CreateAsync();
        var unknown = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkSentAsync(unknown, "brevo", Now));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RescheduleAsync(unknown, Now, 1, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkFailedAsync(unknown, 1, "x", Now));
    }

    [Fact]
    public async Task A_message_can_be_read_by_id_and_an_unknown_id_gives_nothing()
    {
        var (_, store) = await CreateAsync();
        var message = NewMessage(Now);
        await store.EnqueueAsync(message);

        var read = await store.GetAsync(message.Id);

        Assert.Equal(message.Id, read?.Id);
        Assert.Equal("site-a", read?.SiteId);
        Assert.Null(await store.GetAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Marking_a_message_sent_saves_the_provider_message_id_when_there_is_one()
    {
        var (db, store) = await CreateAsync();
        var withId = NewMessage(Now);
        var withoutId = NewMessage(Now);
        await store.EnqueueAsync(withId);
        await store.EnqueueAsync(withoutId);

        await store.MarkSentAsync(withId.Id, "brevo", Now, "provider-id-1");
        await store.MarkSentAsync(withoutId.Id, "brevo", Now);

        Assert.Equal("provider-id-1", (await ReadAsync(db, withId.Id)).ProviderMessageId);
        Assert.Null((await ReadAsync(db, withoutId.Id)).ProviderMessageId);
    }

    [Fact]
    public async Task A_message_marked_suppressed_is_saved_with_the_reason_and_never_claimed_again()
    {
        var (db, store) = await CreateAsync();
        var message = NewMessage(Now);
        await store.EnqueueAsync(message);
        await store.ClaimNextAsync(Now);

        await store.MarkSuppressedAsync(message.Id, "Recipient is suppressed (HardBounce).", Now);

        var read = await ReadAsync(db, message.Id);
        Assert.Equal(MessageStatus.Suppressed, read.Status);
        Assert.Equal("Recipient is suppressed (HardBounce).", read.LastError);
        Assert.Null(await store.ClaimNextAsync(Now.AddDays(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkSuppressedAsync(Guid.NewGuid(), "x", Now));
    }

    [Fact]
    public async Task A_message_is_found_by_site_and_idempotency_key_and_the_pair_is_unique()
    {
        var (_, store) = await CreateAsync();
        var first = QueuedMessage.Create("site-a", new OutgoingEmail("u@example.test", "A", null, "Hi", null, "Hi"), Now, idempotencyKey: "key-1");
        await store.EnqueueAsync(first);

        Assert.Equal(first.Id, (await store.FindByIdempotencyKeyAsync("site-a", "key-1"))?.Id);
        Assert.Null(await store.FindByIdempotencyKeyAsync("site-b", "key-1"));
        Assert.Null(await store.FindByIdempotencyKeyAsync("site-a", "key-2"));

        var second = QueuedMessage.Create("site-a", new OutgoingEmail("u@example.test", "A", null, "Hi", null, "Hi"), Now, idempotencyKey: "key-1");
        await Assert.ThrowsAsync<DuplicateIdempotencyKeyException>(() => store.EnqueueAsync(second));

        var otherSite = QueuedMessage.Create("site-b", new OutgoingEmail("u@example.test", "B", null, "Hi", null, "Hi"), Now, idempotencyKey: "key-1");
        await store.EnqueueAsync(otherSite);
    }

    [Fact]
    public async Task Messages_without_a_key_never_collide()
    {
        var (_, store) = await CreateAsync();

        await store.EnqueueAsync(NewMessage(Now));
        await store.EnqueueAsync(NewMessage(Now));
    }

    [Fact]
    public async Task Many_requests_with_the_same_new_key_at_once_leave_exactly_one_message()
    {
        var (db, store) = await CreateAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            try
            {
                await store.EnqueueAsync(QueuedMessage.Create("site-a", new OutgoingEmail("u@example.test", "A", null, "Hi", null, "Hi"), Now, idempotencyKey: "same"));
                return true;
            }
            catch (DuplicateIdempotencyKeyException)
            {
                return false;
            }
        })));

        Assert.Equal(1, results.Count(r => r));
        await using var ctx = db.CreateDbContext();
        Assert.Equal(1, await ctx.Messages.CountAsync(m => m.IdempotencyKey == "same"));
    }

    [Fact]
    public async Task Sent_failed_and_suppressed_messages_record_when_they_finished_and_others_do_not()
    {
        var (db, store) = await CreateAsync();
        var sent = NewMessage(Now);
        var failed = NewMessage(Now);
        var suppressed = NewMessage(Now);
        var rescheduled = NewMessage(Now);
        foreach (var message in new[] { sent, failed, suppressed, rescheduled })
        {
            await store.EnqueueAsync(message);
        }

        await store.MarkSentAsync(sent.Id, "brevo", Now.AddMinutes(1));
        await store.MarkFailedAsync(failed.Id, 3, "x", Now.AddMinutes(2));
        await store.MarkSuppressedAsync(suppressed.Id, "listed", Now.AddMinutes(3));
        await store.RescheduleAsync(rescheduled.Id, Now.AddHours(1), 1, "temporary");

        Assert.Equal(Now.AddMinutes(1), (await ReadAsync(db, sent.Id)).FinishedAt);
        Assert.Equal(Now.AddMinutes(2), (await ReadAsync(db, failed.Id)).FinishedAt);
        Assert.Equal(Now.AddMinutes(3), (await ReadAsync(db, suppressed.Id)).FinishedAt);
        Assert.Null((await ReadAsync(db, rescheduled.Id)).FinishedAt);
    }


    // API-015: the site's own From address is stored with the message.
    [Fact]
    public async Task A_messages_own_from_address_is_stored_and_none_stays_none()
    {
        var (db, store) = await CreateAsync();
        var own = QueuedMessage.Create(
            "site-a", new OutgoingEmail("user@example.test", "Site A", null, "Hi", null, "Hi", "support@alpha-site.test"), Now);
        var shared = NewMessage(Now);

        await store.EnqueueAsync(own);
        await store.EnqueueAsync(shared);

        Assert.Equal("support@alpha-site.test", (await ReadAsync(db, own.Id)).Email.FromAddress);
        Assert.Null((await ReadAsync(db, shared.Id)).Email.FromAddress);
    }

    [Fact]
    public async Task A_test_message_is_stored_finished_with_its_flag_and_the_worker_never_takes_it()
    {
        // PRV-025
        var (db, store) = await CreateAsync();
        var email = new OutgoingEmail("owner@example.test", "Site A", null, "mailgate test through Brevo", null, "Hi", "support@alpha-site.test");
        var sent = QueuedMessage.CreateTest("site-a", email, "brevo", SendResult.Sent("<id-1@brevo>"), Now);
        var failed = QueuedMessage.CreateTest("site-a", email, "mailjet", SendResult.PermanentFailure("Mailjet: sender not verified"), Now);
        var ordinary = NewMessage(Now.AddMinutes(1));

        await store.EnqueueAsync(sent);
        await store.EnqueueAsync(failed);
        await store.EnqueueAsync(ordinary);

        var readSent = await ReadAsync(db, sent.Id);
        Assert.True(readSent.IsTest);
        Assert.Equal((MessageStatus.Sent, "brevo", "id-1@brevo", (DateTimeOffset?)Now), (readSent.Status, readSent.Provider, readSent.ProviderMessageId, readSent.FinishedAt));
        var readFailed = await ReadAsync(db, failed.Id);
        Assert.True(readFailed.IsTest);
        Assert.Equal((MessageStatus.Failed, "mailjet", "Mailjet: sender not verified"), (readFailed.Status, readFailed.Provider, readFailed.LastError));
        Assert.False((await ReadAsync(db, ordinary.Id)).IsTest);
        Assert.Equal(ordinary.Id, (await store.ClaimNextAsync(Now.AddDays(1)))?.Id);
        Assert.Null(await store.ClaimNextAsync(Now.AddDays(1)));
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

    // QUE-033
    [Fact]
    public async Task Every_recipient_and_file_is_stored_and_comes_back_when_claimed()
    {
        var (_, store) = await CreateAsync();
        var message = ManyRecipients(Now);
        message.Recipients[2].MarkSuppressed();

        await store.EnqueueAsync(message);
        var claimed = await store.ClaimNextAsync(Now);

        Assert.NotNull(claimed);
        Assert.Equal(
            ["0:To:user@example.test:False", "1:To:two@example.test:False", "2:Cc:copy@example.test:True", "3:Bcc:hidden@example.test:False"],
            claimed!.Recipients.Select(r => $"{r.Position}:{r.Kind}:{r.Address}:{r.Suppressed}"));
        Assert.Equal(["a.pdf:application/pdf:3", "b.csv:text/csv:1"], claimed.Email.Files.Select(f => $"{f.FileName}:{f.ContentType}:{f.Content.Length}"));
        Assert.Equal(["user@example.test", "two@example.test", "hidden@example.test"], claimed.SendableEmail()!.AllRecipients.Select(r => r.Address));
        Assert.Equal(4, (await store.GetAsync(message.Id))!.Recipients.Count);
    }

    // SUP-008, DLV-009
    [Fact]
    public async Task Marking_sent_saves_each_recipients_id_and_late_suppression_is_kept()
    {
        var (_, store) = await CreateAsync();
        var message = ManyRecipients(Now);
        await store.EnqueueAsync(message);

        await store.MarkRecipientsSuppressedAsync(message.Id, [3]);
        await store.MarkSentAsync(message.Id, "mailjet", Now, "<10>", new Dictionary<string, string> { ["two@example.test"] = "20" });

        var read = (await store.GetAsync(message.Id))!;
        Assert.Equal(["10", "20", "10", null], read.Recipients.Select(r => r.ProviderMessageId));
        Assert.True(read.Recipients[3].Suppressed);
        Assert.Equal(MessageStatus.Sent, read.Status);
    }
}
