using Mailgate.Infrastructure.Rotation;
using Mailgate.Infrastructure.Tests.Data;

namespace Mailgate.Infrastructure.Tests.Rotation;

[Collection(SqlServerCollection.Name)]
public class SqlUsageStoreTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Day1 = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day2 = Day1.AddDays(1);

    private async Task<(TestDatabase Db, SqlUsageStore Store)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlUsageStore(db));
    }

    [Fact]
    public async Task Usage_starts_at_zero()
    {
        var (_, store) = await CreateAsync();

        Assert.Equal(0, await store.GetCountAsync("brevo", Day1));
    }

    [Fact]
    public async Task Usage_is_stored_and_survives_a_restart()
    {
        var (db, store) = await CreateAsync();

        await store.IncrementAsync("brevo", Day1);
        await store.IncrementAsync("brevo", Day1);

        var afterRestart = new SqlUsageStore(db);
        Assert.Equal(2, await afterRestart.GetCountAsync("brevo", Day1));
    }

    [Fact]
    public async Task Usage_is_kept_separately_per_provider_and_per_window()
    {
        var (_, store) = await CreateAsync();

        await store.IncrementAsync("brevo", Day1);
        await store.IncrementAsync("mailjet", Day1);
        await store.IncrementAsync("mailjet", Day1);
        await store.IncrementAsync("brevo", Day2);

        Assert.Equal(1, await store.GetCountAsync("brevo", Day1));
        Assert.Equal(2, await store.GetCountAsync("mailjet", Day1));
        Assert.Equal(1, await store.GetCountAsync("brevo", Day2));
    }

    // ROT-018: several sends added in one step.
    [Fact]
    public async Task Several_sends_are_added_at_once_and_concurrent_ones_are_not_lost()
    {
        var (_, store) = await CreateAsync();

        await store.IncrementByAsync("brevo", Day1, 5);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.IncrementByAsync("brevo", Day1, 3))));

        Assert.Equal(65, await store.GetCountAsync("brevo", Day1));
    }

    [Fact]
    public async Task Increments_made_at_the_same_time_are_not_lost()
    {
        var (_, store) = await CreateAsync();
        const int count = 40;

        await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(() => store.IncrementAsync("brevo", Day1))));

        Assert.Equal(count, await store.GetCountAsync("brevo", Day1));
    }

    [Fact]
    public async Task Exhausted_until_is_empty_by_default_then_stored_and_replaced_by_a_newer_value()
    {
        var (db, store) = await CreateAsync();
        Assert.Null(await store.GetExhaustedUntilAsync("brevo"));

        await store.SetExhaustedUntilAsync("brevo", Day2);
        Assert.Equal(Day2, await new SqlUsageStore(db).GetExhaustedUntilAsync("brevo"));

        await store.SetExhaustedUntilAsync("brevo", Day2.AddDays(1));
        Assert.Equal(Day2.AddDays(1), await store.GetExhaustedUntilAsync("brevo"));
        Assert.Null(await store.GetExhaustedUntilAsync("mailjet"));
    }
}
