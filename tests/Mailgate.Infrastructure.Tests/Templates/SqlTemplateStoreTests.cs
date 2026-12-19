using Mailgate.Core.Templates;
using Mailgate.Infrastructure.Templates;
using Mailgate.Infrastructure.Tests.Data;

namespace Mailgate.Infrastructure.Tests.Templates;

/// <summary>TPL-001, TPL-008: templates in SQL Server, names unique per site.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlTemplateStoreTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static MessageTemplate Template(string site = "site-a", string name = "welcome") =>
        new(Guid.NewGuid(), site, name, "Welcome, {{name}}", "<p>Hi {{name}} — ✓</p>", null, Now);

    [Fact]
    public async Task A_template_is_stored_found_by_site_and_name_listed_changed_and_removed()
    {
        var store = new SqlTemplateStore(await fixture.CreateDatabaseAsync());
        var welcome = Template();
        var other = Template("site-b");

        Assert.True(await store.AddAsync(welcome));
        Assert.True(await store.AddAsync(other));
        Assert.True(await store.AddAsync(Template(name: "alpha")));

        Assert.Equal(welcome, await store.GetAsync(welcome.Id));
        Assert.Equal(welcome, await store.FindAsync("site-a", "welcome"));
        Assert.Null(await store.FindAsync("site-c", "welcome"));
        Assert.Equal(["site-a/alpha", "site-a/welcome", "site-b/welcome"], (await store.ListAsync()).Select(t => $"{t.SiteId}/{t.Name}"));

        var changed = welcome with { SiteId = "site-z", Name = "hello", Subject = "Hello", HtmlBody = null, TextBody = "Plain", UpdatedAt = Now.AddHours(1) };
        Assert.True(await store.UpdateAsync(changed));
        Assert.Equal(changed with { SiteId = "site-a" }, await store.GetAsync(welcome.Id));

        Assert.True(await store.RemoveAsync(welcome.Id));
        Assert.False(await store.RemoveAsync(welcome.Id));
        Assert.Null(await store.GetAsync(welcome.Id));
        Assert.False(await store.UpdateAsync(changed));
    }

    [Fact]
    public async Task A_taken_name_in_the_same_site_stores_nothing()
    {
        var store = new SqlTemplateStore(await fixture.CreateDatabaseAsync());
        await store.AddAsync(Template());
        var reset = Template(name: "reset");
        await store.AddAsync(reset);

        Assert.False(await store.AddAsync(Template()));
        Assert.False(await store.UpdateAsync(reset with { Name = "welcome" }));
        Assert.Equal("reset", (await store.GetAsync(reset.Id))!.Name);
        Assert.Equal(2, (await store.ListAsync()).Count);
    }
}
