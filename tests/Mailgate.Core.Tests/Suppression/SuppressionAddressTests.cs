using Mailgate.Core.Suppression;

namespace Mailgate.Core.Tests.Suppression;

public class SuppressionAddressTests
{
    [Theory]
    [InlineData("User@Example.TEST", "user@example.test")]
    [InlineData("  user@example.test  ", "user@example.test")]
    [InlineData("USER+Tag@Example.Test", "user+tag@example.test")]
    public void Addresses_are_trimmed_and_lower_cased(string raw, string expected)
    {
        Assert.Equal(expected, SuppressionAddress.Normalize(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nothing_to_normalise_gives_no_address(string? raw)
    {
        Assert.Null(SuppressionAddress.Normalize(raw));
    }
}
