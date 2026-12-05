using Mailgate.Core.Delivery;

namespace Mailgate.Core.Tests.Delivery;

public class ProviderMessageIdsTests
{
    [Theory]
    [InlineData("abc-123", "abc-123")]
    [InlineData("  abc-123  ", "abc-123")]
    [InlineData("<201798300811.5787683@relay.domain.com>", "201798300811.5787683@relay.domain.com")]
    [InlineData(" <abc@x> ", "abc@x")]
    public void Trims_whitespace_and_angle_brackets(string raw, string expected)
    {
        Assert.Equal(expected, ProviderMessageIds.Normalize(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<>")]
    [InlineData(" < > ")]
    public void Nothing_left_means_no_id(string? raw)
    {
        Assert.Null(ProviderMessageIds.Normalize(raw));
    }
}
