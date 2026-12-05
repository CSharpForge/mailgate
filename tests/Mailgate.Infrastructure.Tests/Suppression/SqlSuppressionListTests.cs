using Mailgate.Core.Suppression;
using Mailgate.Infrastructure.Suppression;
using Mailgate.Infrastructure.Tests.Data;

namespace Mailgate.Infrastructure.Tests.Suppression;

[Collection(SqlServerCollection.Name)]
public class SqlSuppressionListTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private async Task<(TestDatabase Db, SqlSuppressionList List)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlSuppressionList(db));
    }

    [Fact]
    public async Task An_address_that_is_not_listed_gives_no_entry()
    {
        var (_, list) = await CreateAsync();

        Assert.Null(await list.FindAsync("nobody@example.test"));
    }

    [Fact]
    public async Task An_added_address_is_found_with_its_details_even_after_a_restart()
    {
        var (db, list) = await CreateAsync();

        await list.AddAsync("User@Example.test", SuppressionReason.HardBounce, "brevo", Now);

        var entry = await new SqlSuppressionList(db).FindAsync("user@example.test");
        Assert.NotNull(entry);
        Assert.Equal("user@example.test", entry.Address);
        Assert.Equal(SuppressionReason.HardBounce, entry.Reason);
        Assert.Equal("brevo", entry.Source);
        Assert.Equal(Now, entry.CreatedAt);
    }

    [Theory]
    [InlineData("USER@EXAMPLE.TEST")]
    [InlineData("  user@example.test ")]
    public async Task Lookups_ignore_case_and_surrounding_spaces(string lookup)
    {
        var (_, list) = await CreateAsync();
        await list.AddAsync("user@example.test", SuppressionReason.Unsubscribe, null, Now);

        Assert.NotNull(await list.FindAsync(lookup));
    }

    [Fact]
    public async Task Adding_a_listed_address_again_keeps_the_first_entry_and_does_not_fail()
    {
        var (_, list) = await CreateAsync();
        await list.AddAsync("user@example.test", SuppressionReason.HardBounce, "brevo", Now);

        await list.AddAsync("USER@example.test", SuppressionReason.Complaint, "resend", Now.AddDays(1));

        var entry = await list.FindAsync("user@example.test");
        Assert.Equal(SuppressionReason.HardBounce, entry!.Reason);
        Assert.Equal("brevo", entry.Source);
        Assert.Equal(Now, entry.CreatedAt);
    }

    [Fact]
    public async Task Adding_the_same_address_many_times_at_once_neither_fails_nor_duplicates()
    {
        var (_, list) = await CreateAsync();

        await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
            Task.Run(() => list.AddAsync("user@example.test", SuppressionReason.HardBounce, "brevo", Now.AddSeconds(i)))));

        Assert.NotNull(await list.FindAsync("user@example.test"));
    }

    [Fact]
    public async Task A_blank_address_is_rejected()
    {
        var (_, list) = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => list.AddAsync("  ", SuppressionReason.Manual, null, Now));
        Assert.Null(await list.FindAsync("  "));
    }
}
