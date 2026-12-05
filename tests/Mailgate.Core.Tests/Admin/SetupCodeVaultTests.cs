using Mailgate.Core.Admin;

namespace Mailgate.Core.Tests.Admin;

public class SetupCodeVaultTests
{
    [Fact]
    public void No_code_matches_before_one_is_issued()
    {
        var vault = new SetupCodeVault();

        Assert.False(vault.IsActive);
        Assert.False(vault.Verify("anything"));
        Assert.False(vault.Verify(null));
        Assert.False(vault.Verify(""));
    }

    [Fact]
    public void An_issued_code_has_at_least_128_bits_and_is_different_each_time()
    {
        var first = new SetupCodeVault().Issue();
        var second = new SetupCodeVault().Issue();

        // Base 32 gives 5 bits per character: 26 characters is 130 bits. Dashes are only for reading.
        Assert.True(first.Replace("-", "").Length >= 26);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void The_issued_code_verifies_however_it_is_typed()
    {
        var vault = new SetupCodeVault();
        var code = vault.Issue();

        Assert.True(vault.IsActive);
        Assert.True(vault.Verify(code));
        Assert.True(vault.Verify(code.ToLowerInvariant()));
        Assert.True(vault.Verify(code.Replace("-", "")));
        Assert.True(vault.Verify("  " + code.Replace("-", " ") + "  "));
    }

    [Fact]
    public void A_wrong_code_does_not_verify_even_when_it_differs_by_one_character()
    {
        var vault = new SetupCodeVault();
        var code = vault.Issue();
        var flipped = (code[0] == 'A' ? 'B' : 'A') + code[1..];

        Assert.False(vault.Verify(flipped));
        Assert.False(vault.Verify(code[..^1]));
        Assert.False(vault.Verify(code + "A"));
    }

    [Fact]
    public void A_revoked_code_stops_working()
    {
        var vault = new SetupCodeVault();
        var code = vault.Issue();

        vault.Revoke();

        Assert.False(vault.IsActive);
        Assert.False(vault.Verify(code));
    }

    [Fact]
    public void Issuing_again_replaces_the_old_code()
    {
        var vault = new SetupCodeVault();
        var old = vault.Issue();

        var replacement = vault.Issue();

        Assert.False(vault.Verify(old));
        Assert.True(vault.Verify(replacement));
    }
}
