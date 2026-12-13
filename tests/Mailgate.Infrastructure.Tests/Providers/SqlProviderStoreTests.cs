using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Providers;
using Mailgate.Infrastructure.Secrets;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>PRV-009, PRV-012, PRV-014: the providers table in SQL Server.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlProviderStoreTests(SqlServerFixture fixture)
{
    private const string Key = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private static readonly SecretBox Box = new(Key);
    private readonly FixedTime _time = new();

    private static ProviderSettings Settings(string name, string apiKey = "not-a-real-key", string? webhook = "hook-secret", int limit = 300, QuotaWindow window = QuotaWindow.Daily) =>
        new(name, new QuotaPolicy(limit, window), new Dictionary<string, string> { ["ApiKey"] = apiKey, ["Region"] = "EU" }, webhook);

    private async Task<(TestDatabase Db, SqlProviderStore Store)> CreateAsync()
    {
        var db = await fixture.CreateDatabaseAsync();
        return (db, new SqlProviderStore(db, Box, _time));
    }

    [Fact]
    public async Task A_new_database_has_no_providers_and_no_from_address()
    {
        var (_, store) = await CreateAsync();

        Assert.Empty(await store.ListAsync());
        Assert.Null(await store.GetSenderAddressAsync());
    }

    [Fact]
    public async Task Providers_come_back_in_the_order_added_with_every_value_after_a_restart()
    {
        var (db, store) = await CreateAsync();

        Assert.True(await store.AddAsync(Settings("postmark", limit: 3000, window: QuotaWindow.Monthly)));
        Assert.True(await store.AddAsync(Settings("brevo", webhook: null)));
        var listed = await new SqlProviderStore(db, Box, _time).ListAsync();

        Assert.Equal(["postmark", "brevo"], listed.Select(p => p.Name));
        var postmark = listed[0];
        Assert.True(postmark.Readable);
        Assert.Equal(new QuotaPolicy(3000, QuotaWindow.Monthly), postmark.Quota);
        Assert.Equal("not-a-real-key", postmark.Values!["ApiKey"]);
        Assert.Equal("EU", postmark.Values["Region"]);
        Assert.Equal("hook-secret", postmark.WebhookSecret);
        Assert.Null(listed[1].WebhookSecret);
    }

    [Fact]
    public async Task A_name_is_added_once_in_any_letter_case()
    {
        var (_, store) = await CreateAsync();

        Assert.True(await store.AddAsync(Settings("brevo")));
        Assert.False(await store.AddAsync(Settings("BREVO")));
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Secrets_are_stored_only_encrypted()
    {
        var (db, store) = await CreateAsync();

        await store.AddAsync(Settings("brevo", apiKey: "xkeysib-plaintext-marker", webhook: "hook-plaintext-marker"));

        await using var ctx = db.CreateDbContext();
        var row = await ctx.Providers.SingleAsync();
        Assert.DoesNotContain("plaintext-marker", row.Secrets);
        Assert.DoesNotContain("plaintext-marker", row.WebhookSecret);
        Assert.StartsWith("v1.", row.Secrets);
    }

    [Fact]
    public async Task Update_replaces_the_values_and_remove_deletes_the_row_but_keeps_usage_counts()
    {
        var (db, store) = await CreateAsync();
        await store.AddAsync(Settings("brevo"));
        await using (var ctx = db.CreateDbContext())
        {
            ctx.ProviderUsage.Add(new ProviderUsage { Provider = "brevo", WindowStart = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero), Used = 7 });
            await ctx.SaveChangesAsync();
        }

        await store.UpdateAsync(Settings("Brevo", apiKey: "new-key", webhook: null, limit: 5));
        var updated = Assert.Single(await store.ListAsync());
        Assert.Equal(("new-key", (string?)null, 5), (updated.Values!["ApiKey"], updated.WebhookSecret, updated.Quota.Limit));

        await store.RemoveAsync("BREVO");
        Assert.Empty(await store.ListAsync());
        await using var check = db.CreateDbContext();
        Assert.Equal(7, (await check.ProviderUsage.SingleAsync()).Used);
    }

    [Fact]
    public async Task The_order_can_be_changed()
    {
        var (_, store) = await CreateAsync();
        await store.AddAsync(Settings("a"));
        await store.AddAsync(Settings("b"));
        await store.AddAsync(Settings("c"));

        await store.SetOrderAsync(["c", "A", "b"]);

        Assert.Equal(["c", "a", "b"], (await store.ListAsync()).Select(p => p.Name));
    }

    [Fact]
    public async Task A_provider_stored_under_another_key_or_with_a_row_copied_from_another_provider_comes_back_unreadable()
    {
        var (db, store) = await CreateAsync();
        await store.AddAsync(Settings("brevo"));
        await store.AddAsync(Settings("mailjet"));
        await using (var ctx = db.CreateDbContext())
        {
            var rows = await ctx.Providers.ToListAsync();
            rows.Single(r => r.Name == "mailjet").Secrets = rows.Single(r => r.Name == "brevo").Secrets;
            await ctx.SaveChangesAsync();
        }

        var withOtherKey = await new SqlProviderStore(db, new SecretBox(new string('a', 64)), _time).ListAsync();
        var copied = await store.ListAsync();

        Assert.All(withOtherKey, p => Assert.False(p.Readable));
        Assert.All(withOtherKey, p => Assert.Null(p.Values));
        Assert.True(copied.Single(p => p.Name == "brevo").Readable);
        Assert.False(copied.Single(p => p.Name == "mailjet").Readable);
    }

    [Fact]
    public async Task The_from_address_is_stored_and_replaced()
    {
        var (db, store) = await CreateAsync();

        await store.SetSenderAddressAsync("a@example.test");
        await store.SetSenderAddressAsync("b@example.test");

        Assert.Equal("b@example.test", await new SqlProviderStore(db, Box, _time).GetSenderAddressAsync());
    }

    [Fact]
    public async Task A_provider_without_a_limit_comes_back_without_one()
    {
        var (db, store) = await CreateAsync();

        await store.AddAsync(new ProviderSettings("smtp", new QuotaPolicy(null, QuotaWindow.Daily), new Dictionary<string, string> { ["Host"] = "smtp.example.test" }, null));

        var smtp = Assert.Single(await new SqlProviderStore(db, Box, _time).ListAsync());
        Assert.Null(smtp.Quota.Limit);
        Assert.Equal(QuotaWindow.Daily, smtp.Quota.Window);
    }

    // PRV-017: sending domains are stored with the provider, in the clear (they are not secret), and replaced on edit.
    [Fact]
    public async Task Sending_domains_are_stored_read_back_and_replaced()
    {
        var (db, store) = await CreateAsync();

        await store.AddAsync(Settings("resend") with { Domains = ["alpha-site.test"] });
        await store.AddAsync(Settings("brevo"));
        var listed = await new SqlProviderStore(db, Box, _time).ListAsync();
        Assert.Equal(["alpha-site.test"], listed[0].Domains);
        Assert.Empty(listed[1].Domains ?? []);

        await store.UpdateAsync(Settings("resend") with { Domains = ["beta-site.test", "other.test"] });
        Assert.Equal(["beta-site.test", "other.test"], (await new SqlProviderStore(db, Box, _time).ListAsync())[0].Domains);
    }
}

internal sealed class FixedTime : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
}
