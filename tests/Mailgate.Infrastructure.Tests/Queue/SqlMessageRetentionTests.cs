using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Queue;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mailgate.Infrastructure.Tests.Queue;

/// <summary>ADM-061 to ADM-063 against a real SQL Server, and the migration that added the finished time.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlMessageRetentionTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static QueuedMessage Message(string to = "a@example.test") =>
        QueuedMessage.Create("site-a", new OutgoingEmail(to, "Name", "reply@example.test", "Subject", "<p>html</p>", "text"), Now.AddDays(-200));

    private static async Task SaveAsync(TestDatabase db, params QueuedMessage[] messages)
    {
        await using var ctx = db.CreateDbContext();
        ctx.Messages.AddRange(messages);
        await ctx.SaveChangesAsync();
    }

    private static async Task<QueuedMessage?> ReadAsync(TestDatabase db, Guid id)
    {
        await using var ctx = db.CreateDbContext();
        return await ctx.Messages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id);
    }

    private async Task<(TestDatabase Db, SqlMessageRetention Retention)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlMessageRetention(db));
    }

    [Theory]
    [InlineData(MessageStatus.Sent)]
    [InlineData(MessageStatus.Failed)]
    [InlineData(MessageStatus.Suppressed)]
    public async Task Blanking_erases_subject_and_bodies_and_keeps_everything_else(MessageStatus status)
    {
        var (db, retention) = await CreateAsync();
        var message = Message();
        switch (status)
        {
            case MessageStatus.Sent: message.MarkSent("brevo", Now.AddDays(-8), "pm-1"); break;
            case MessageStatus.Failed: message.MarkFailed(4, "boom", Now.AddDays(-8)); break;
            default: message.MarkSuppressed("listed", Now.AddDays(-8)); break;
        }

        await SaveAsync(db, message);

        var count = await retention.EraseContentAsync(Now.AddDays(-7));

        Assert.Equal(1, count);
        var read = (await ReadAsync(db, message.Id))!;
        Assert.Equal(("", null, null), (read.Email.Subject, read.Email.HtmlBody, read.Email.TextBody));
        Assert.Equal(("a@example.test", "Name", "reply@example.test"), (read.Email.To, read.Email.FromName, read.Email.ReplyTo));
        Assert.Equal((status, message.Provider, message.LastError, message.FinishedAt), (read.Status, read.Provider, read.LastError, read.FinishedAt));
        Assert.Equal(message.Attempts, read.Attempts);
    }

    [Fact]
    public async Task Blanking_leaves_recent_messages_and_counts_each_message_only_once()
    {
        var (db, retention) = await CreateAsync();
        var old = Message();
        old.MarkSent("brevo", Now.AddDays(-8));
        var recent = Message();
        recent.MarkSent("brevo", Now.AddDays(-6));
        await SaveAsync(db, old, recent);

        Assert.Equal(1, await retention.EraseContentAsync(Now.AddDays(-7)));
        Assert.Equal(0, await retention.EraseContentAsync(Now.AddDays(-7)));
        Assert.Equal("Subject", (await ReadAsync(db, recent.Id))!.Email.Subject);
    }

    [Fact]
    public async Task Queued_and_sending_messages_are_never_blanked_or_deleted_even_when_very_old()
    {
        var (db, retention) = await CreateAsync();
        var queued = Message();
        var sending = Message();
        sending.MarkSending();
        await SaveAsync(db, queued, sending);

        Assert.Equal(0, await retention.EraseContentAsync(Now.AddYears(10)));
        Assert.Equal(0, await retention.DeleteAsync(Now.AddYears(10)));

        Assert.Equal("Subject", (await ReadAsync(db, queued.Id))!.Email.Subject);
        Assert.NotNull(await ReadAsync(db, sending.Id));
    }

    [Fact]
    public async Task A_final_message_with_no_recorded_finish_time_is_not_touched()
    {
        var (db, retention) = await CreateAsync();
        var message = Message();
        await SaveAsync(db, message);
        await using (var ctx = db.CreateDbContext())
        {
            await ctx.Database.ExecuteSqlInterpolatedAsync($"UPDATE Messages SET Status = 'Failed', FinishedAt = NULL WHERE Id = {message.Id}");
        }

        Assert.Equal(0, await retention.EraseContentAsync(Now.AddYears(10)));
        Assert.Equal(0, await retention.DeleteAsync(Now.AddYears(10)));
        Assert.NotNull(await ReadAsync(db, message.Id));
    }

    [Fact]
    public async Task Deleting_removes_only_final_messages_that_are_old_enough()
    {
        var (db, retention) = await CreateAsync();
        var old = Message();
        old.MarkFailed(3, "x", Now.AddDays(-91));
        var recent = Message();
        recent.MarkSent("brevo", Now.AddDays(-89));
        var queued = Message();
        await SaveAsync(db, old, recent, queued);

        var count = await retention.DeleteAsync(Now.AddDays(-90));

        Assert.Equal(1, count);
        Assert.Null(await ReadAsync(db, old.Id));
        Assert.NotNull(await ReadAsync(db, recent.Id));
        Assert.NotNull(await ReadAsync(db, queued.Id));
    }

    [Fact]
    public async Task The_migration_gives_messages_that_already_finished_a_finish_time_and_leaves_the_others_without()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        var template = fixture.CreateDatabaseAsync();
        var db = await template; // a migrated database, only used to learn the server's connection string
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.CreateDbContext().Database.GetConnectionString()) { InitialCatalog = name }.ConnectionString;
        var options = new DbContextOptionsBuilder<MailgateDbContext>().UseSqlServer(connection).Options;
        await using var ctx = new MailgateDbContext(options);
        var migrator = ctx.GetService<IMigrator>();
        await migrator.MigrateAsync("20261205084724_OwnerAccountAndAudit");

        var sentId = Guid.NewGuid();
        var failedId = Guid.NewGuid();
        var queuedId = Guid.NewGuid();
        var sentAt = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        var createdAt = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
        foreach (var (id, status) in new[] { (sentId, "Sent"), (failedId, "Failed"), (queuedId, "Queued") })
        {
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Messages (Id, SiteId, Status, Attempts, CreatedAt, NextAttemptAt, SentAt, [To], FromName, Subject)
                VALUES ({id}, 'site-a', {status}, 0, {createdAt}, {createdAt}, {(status == "Sent" ? sentAt : (DateTimeOffset?)null)}, 'a@example.test', 'N', 'S')
                """);
        }

        await migrator.MigrateAsync();

        var finished = await ctx.Messages.AsNoTracking().ToDictionaryAsync(m => m.Id, m => m.FinishedAt);
        Assert.Equal(sentAt, finished[sentId]);
        Assert.Equal(createdAt, finished[failedId]);
        Assert.Null(finished[queuedId]);
    }
}
