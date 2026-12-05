using Mailgate.Core.Admin;
using Mailgate.Core.Suppression;
using Mailgate.TestSupport;

namespace Mailgate.Core.Tests.Admin;

/// <summary>ADM-031 and ADM-032: adding and removing suppression entries by hand.</summary>
public class SuppressionAdminTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly InMemorySuppressionList _list = new();
    private readonly InMemoryAuditLog _audit = new();

    private SuppressionAdmin Create() => new(_list, _audit, new FakeTime(Now));

    [Fact]
    public async Task Adding_stores_the_address_in_lower_case_with_reason_manual_and_source_admin_and_audits_it()
    {
        var outcome = await Create().AddAsync("  Someone@Example.COM ", "10.0.0.5");

        Assert.Equal(SuppressionAddOutcome.Added, outcome);
        var entry = await _list.FindAsync("someone@example.com");
        Assert.Equal(new SuppressionEntry("someone@example.com", SuppressionReason.Manual, "admin", Now), entry);
        var audit = Assert.Single(_audit.Entries);
        Assert.Equal(("suppression.added", "someone@example.com", "10.0.0.5", Now), (audit.Action, audit.Target, audit.Address, audit.At));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("not-an-address")]
    [InlineData("Name <a@example.com>")]
    [InlineData("a@example.com, b@example.com")]
    [InlineData("a@exa mple.com")]
    [InlineData("a@example.com\r\nBcc: x@example.com")]
    public async Task An_address_that_is_not_one_plain_address_is_refused_and_changes_nothing(string? address)
    {
        var outcome = await Create().AddAsync(address, "10.0.0.5");

        Assert.Equal(SuppressionAddOutcome.Invalid, outcome);
        Assert.Empty(_audit.Entries);
        Assert.Null(await _list.FindAsync(address ?? "x"));
    }

    [Fact]
    public async Task An_address_that_is_already_listed_keeps_its_entry_and_writes_no_audit_entry()
    {
        await _list.AddAsync("a@example.com", SuppressionReason.HardBounce, "brevo", Now.AddDays(-3));

        var outcome = await Create().AddAsync("A@Example.com", "10.0.0.5");

        Assert.Equal(SuppressionAddOutcome.AlreadyListed, outcome);
        Assert.Equal(SuppressionReason.HardBounce, (await _list.FindAsync("a@example.com"))!.Reason);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Removing_deletes_the_entry_and_audits_it()
    {
        await _list.AddAsync("a@example.com", SuppressionReason.Complaint, "mailjet", Now.AddDays(-3));

        var found = await Create().RemoveAsync(" A@example.com", "10.0.0.5");

        Assert.True(found);
        Assert.Null(await _list.FindAsync("a@example.com"));
        var audit = Assert.Single(_audit.Entries);
        Assert.Equal(("suppression.removed", "a@example.com", "10.0.0.5"), (audit.Action, audit.Target, audit.Address));
    }

    [Fact]
    public async Task Removing_an_address_that_is_not_listed_says_so_and_writes_no_audit_entry()
    {
        var found = await Create().RemoveAsync("nobody@example.com", "10.0.0.5");

        Assert.False(found);
        Assert.Empty(_audit.Entries);
    }
}
