using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Dns;
using Mailgate.Infrastructure.Tests.Data;

namespace Mailgate.Infrastructure.Tests.Dns;

/// <summary>DOM-023: each domain's last health result in SQL Server, one per domain.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlDomainHealthStoreTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_result_is_stored_read_back_and_replaced_by_the_next()
    {
        var store = new SqlDomainHealthStore(await fixture.CreateDatabaseAsync());
        Assert.Null(await store.GetAsync("example.test"));

        await store.SaveAsync(new DomainHealthReport("example.test", Now,
        [
            new DomainFinding("spf-lookups", FindingSeverity.Error, "Too many lookups: \"11\" <b>"),
            new DomainFinding("dmarc-none", FindingSeverity.Info, "p=none"),
        ]));
        var first = await store.GetAsync("Example.Test");

        Assert.NotNull(first);
        Assert.Equal(Now, first.CheckedAt);
        Assert.Equal([("spf-lookups", FindingSeverity.Error, "Too many lookups: \"11\" <b>"), ("dmarc-none", FindingSeverity.Info, "p=none")],
            first.Findings.Select(f => (f.Code, f.Severity, f.Text)));

        await store.SaveAsync(new DomainHealthReport("example.test", Now.AddDays(1), []));
        var second = await store.GetAsync("example.test");

        Assert.Equal(Now.AddDays(1), second!.CheckedAt);
        Assert.Empty(second.Findings);
    }

    [Fact]
    public async Task Lists_every_domain_in_order()
    {
        var store = new SqlDomainHealthStore(await fixture.CreateDatabaseAsync());
        await store.SaveAsync(new DomainHealthReport("two.test", Now, []));
        await store.SaveAsync(new DomainHealthReport("one.test", Now, [new DomainFinding("dmarc-missing", FindingSeverity.Warning, "x")]));

        var reports = await store.ListAsync();

        Assert.Equal(["one.test", "two.test"], reports.Select(r => r.Domain));
        Assert.Equal(FindingSeverity.Warning, reports[0].Worst);
    }
}
