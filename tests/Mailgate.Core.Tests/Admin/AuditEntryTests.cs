using Mailgate.Core.Admin;

namespace Mailgate.Core.Tests.Admin;

public class AuditEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Keeps_the_action_target_and_address_as_given()
    {
        var entry = AuditEntry.Create(Now, "signin.succeeded", "owner", "192.168.0.5");

        Assert.Equal((Now, "signin.succeeded", "owner", "192.168.0.5"), (entry.At, entry.Action, entry.Target, entry.Address));
    }

    [Fact]
    public void Long_values_are_cut_to_the_column_limits()
    {
        var entry = AuditEntry.Create(Now, new string('a', 100), new string('t', 500), new string('d', 100));

        Assert.Equal(AuditEntry.MaxActionLength, entry.Action.Length);
        Assert.Equal(AuditEntry.MaxTargetLength, entry.Target!.Length);
        Assert.Equal(AuditEntry.MaxAddressLength, entry.Address!.Length);
    }

    [Fact]
    public void Control_characters_are_replaced_so_a_value_cannot_forge_a_log_line()
    {
        var entry = AuditEntry.Create(Now, "site.created", "bad\r\nsignin.succeeded owner", null);

        Assert.DoesNotContain('\r', entry.Target!);
        Assert.DoesNotContain('\n', entry.Target!);
    }

    [Fact]
    public void A_blank_action_is_refused()
    {
        Assert.Throws<ArgumentException>(() => AuditEntry.Create(Now, " ", null, null));
    }
}
