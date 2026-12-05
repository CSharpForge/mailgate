using Mailgate.Core.Admin;

namespace Mailgate.Core.Tests.Admin;

/// <summary>ADM-022: the log shows a recipient only as the first character, three stars and the domain.</summary>
public class RecipientMaskTests
{
    [Theory]
    [InlineData("alice@example.com", "a***@example.com")]
    [InlineData("a@example.com", "a***@example.com")]
    [InlineData("Alice.Smith+tag@Mail.Example.com", "A***@Mail.Example.com")]
    [InlineData("émile@example.com", "é***@example.com")]
    [InlineData("\U0001F600x@example.com", "\U0001F600***@example.com")]
    public void Keeps_the_first_character_and_the_whole_domain(string address, string expected) =>
        Assert.Equal(expected, RecipientMask.Mask(address));

    [Fact]
    public void Splits_at_the_last_at_sign_so_the_domain_is_always_the_real_one() =>
        Assert.Equal("\"***@example.com", RecipientMask.Mask("\"a@evil.com\"@example.com"));

    [Theory]
    [InlineData("@example.com", "***@example.com")]
    [InlineData("no-at-sign", "***")]
    [InlineData("", "***")]
    [InlineData(null, "***")]
    public void Never_shows_more_than_the_rule_allows_for_odd_values(string? address, string expected) =>
        Assert.Equal(expected, RecipientMask.Mask(address));

    [Fact]
    public void A_masked_address_never_contains_the_rest_of_the_local_part()
    {
        var masked = RecipientMask.Mask("secretperson@example.com");

        Assert.DoesNotContain("ecret", masked);
        Assert.DoesNotContain("person", masked);
    }
}
