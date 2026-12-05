using Mailgate.Core.Sites;

namespace Mailgate.Core.Tests.Sites;

public class SiteKeysTests
{
    [Fact]
    public void A_key_is_256_bits_as_64_lowercase_hex_characters()
    {
        var key = SiteKeys.Generate();

        Assert.Matches("^[0-9a-f]{64}$", key);
    }

    [Fact]
    public void Every_key_is_different()
    {
        var keys = Enumerable.Range(0, 200).Select(_ => SiteKeys.Generate()).ToList();

        Assert.Equal(200, keys.Distinct().Count());
    }

    [Fact]
    public void A_key_is_never_a_valid_hash_of_itself_so_the_two_cannot_be_mixed_up()
    {
        var key = SiteKeys.Generate();

        Assert.NotEqual(key, ApiKeyAuthenticator.Hash(key));
        Assert.Matches("^[0-9a-f]{64}$", ApiKeyAuthenticator.Hash(key));
    }
}
