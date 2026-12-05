using Mailgate.Core.Submission;

namespace Mailgate.Core.Tests.Submission;

public class IdempotencyKeysTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("6f1c0d6e-3a5f-4b3b-9d3e-0d2d6a1f9b11")]
    [InlineData("order-1234_attempt.2:retry")]
    public void Printable_keys_of_1_to_128_characters_are_valid(string key)
    {
        Assert.True(IdempotencyKeys.IsValid(key));
    }

    [Fact]
    public void A_key_of_exactly_128_characters_is_valid_and_129_is_not()
    {
        Assert.True(IdempotencyKeys.IsValid(new string('k', 128)));
        Assert.False(IdempotencyKeys.IsValid(new string('k', 129)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("has space")]
    [InlineData("tab\there")]
    [InlineData("line\r\nbreak")]
    [InlineData("caf\u00e9")]
    public void Empty_keys_and_keys_with_spaces_control_or_non_ascii_characters_are_invalid(string? key)
    {
        Assert.False(IdempotencyKeys.IsValid(key));
    }
}
