using Mailgate.Core.Admin;
using Mailgate.Infrastructure.Audit;
using Mailgate.Infrastructure.Tests.Data;

namespace Mailgate.Infrastructure.Tests.Audit;

[Collection(SqlServerCollection.Name)]
public class SqlAuditLogTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private async Task<(TestDatabase Db, SqlAuditLog Log)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlAuditLog(db));
    }

    [Fact]
    public async Task A_new_log_is_empty()
    {
        var (_, log) = await CreateAsync();

        Assert.Empty(await log.ListAsync(0, 50));
    }

    [Fact]
    public async Task Entries_come_back_newest_first_with_every_field_even_after_a_restart()
    {
        var (db, log) = await CreateAsync();
        await log.AppendAsync(AuditEntry.Create(Start, "owner.created", "owner", "192.168.0.5"));
        await log.AppendAsync(AuditEntry.Create(Start.AddMinutes(1), "signin.failed", null, "10.0.0.9"));

        var restarted = await new SqlAuditLog(db).ListAsync(0, 50);

        Assert.Equal(["signin.failed", "owner.created"], restarted.Select(e => e.Action).ToList());
        Assert.Equal(("owner.created", "owner", "192.168.0.5", Start), (restarted[1].Action, restarted[1].Target, restarted[1].Address, restarted[1].At));
        Assert.Null(restarted[0].Target);
    }

    [Fact]
    public async Task Entries_made_at_the_same_moment_keep_the_order_they_were_written_in_newest_first()
    {
        var (_, log) = await CreateAsync();
        foreach (var action in new[] { "a.one", "a.two", "a.three" })
        {
            await log.AppendAsync(AuditEntry.Create(Start, action, null, null));
        }

        Assert.Equal(["a.three", "a.two", "a.one"], (await log.ListAsync(0, 50)).Select(e => e.Action).ToList());
    }

    [Fact]
    public async Task Paging_skips_and_takes()
    {
        var (_, log) = await CreateAsync();
        for (var i = 0; i < 5; i++)
        {
            await log.AppendAsync(AuditEntry.Create(Start.AddMinutes(i), $"a.{i}", null, null));
        }

        var page = await log.ListAsync(skip: 1, take: 2);

        Assert.Equal(["a.3", "a.2"], page.Select(e => e.Action).ToList());
    }

    [Fact]
    public async Task The_count_is_the_number_of_entries()
    {
        var (_, log) = await CreateAsync();
        await log.AppendAsync(AuditEntry.Create(Start, "a.one", null, null));
        await log.AppendAsync(AuditEntry.Create(Start, "a.two", null, null));

        Assert.Equal(2, await log.CountAsync());
    }
}
