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

    [Fact]
    public async Task Listing_gives_the_newest_entries_first_in_pages_with_the_total()
    {
        var (_, list) = await CreateAsync();
        for (var i = 0; i < 5; i++)
        {
            await list.AddAsync($"user{i}@example.test", SuppressionReason.Manual, "admin", Now.AddMinutes(i));
        }

        var first = await list.ListAsync(null, 0, 2);
        var last = await list.ListAsync(null, 4, 2);

        Assert.Equal(5, first.Total);
        Assert.Equal(["user4@example.test", "user3@example.test"], first.Entries.Select(e => e.Address).ToList());
        Assert.Equal(["user0@example.test"], last.Entries.Select(e => e.Address).ToList());
        Assert.Equal((SuppressionReason.Manual, "admin", Now.AddMinutes(4)), (first.Entries[0].Reason, first.Entries[0].Source, first.Entries[0].CreatedAt));
    }

    [Fact]
    public async Task Searching_keeps_the_addresses_that_contain_the_text_ignoring_case_and_the_total_counts_only_those()
    {
        var (_, list) = await CreateAsync();
        await list.AddAsync("anna@example.test", SuppressionReason.Manual, "admin", Now);
        await list.AddAsync("joanna@other.test", SuppressionReason.Complaint, "brevo", Now.AddMinutes(1));
        await list.AddAsync("bob@example.test", SuppressionReason.HardBounce, "brevo", Now.AddMinutes(2));

        var page = await list.ListAsync("  ANNA ", 0, 50);

        Assert.Equal(2, page.Total);
        Assert.Equal(["joanna@other.test", "anna@example.test"], page.Entries.Select(e => e.Address).ToList());
    }

    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("[a-z]")]
    public async Task Wildcard_characters_in_a_search_are_taken_literally(string text)
    {
        var (_, list) = await CreateAsync();
        await list.AddAsync("anna@example.test", SuppressionReason.Manual, "admin", Now);

        var page = await list.ListAsync(text, 0, 50);

        Assert.Empty(page.Entries);
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task Removing_deletes_the_entry_so_the_address_may_be_mailed_again_and_says_whether_it_was_there()
    {
        var (db, list) = await CreateAsync();
        await list.AddAsync("anna@example.test", SuppressionReason.Complaint, "brevo", Now);

        Assert.True(await list.RemoveAsync("ANNA@example.test "));
        Assert.Null(await new SqlSuppressionList(db).FindAsync("anna@example.test"));
        Assert.False(await list.RemoveAsync("anna@example.test"));
        Assert.False(await list.RemoveAsync("never@example.test"));
    }
}
