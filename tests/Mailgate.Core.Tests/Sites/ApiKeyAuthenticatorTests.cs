using Mailgate.Core.Sites;

namespace Mailgate.Core.Tests.Sites;

public class ApiKeyAuthenticatorTests
{
    private const string KeyA = "key-for-site-a-0123456789abcdef";
    private const string KeyB = "key-for-site-b-0123456789abcdef";

    private static Site SiteA(string? hash = null, int rate = 60) =>
        new("site-a", "Site A", null, hash ?? ApiKeyAuthenticator.Hash(KeyA), rate);

    private static Site SiteB() => new("site-b", "Site B", "help@example.test", ApiKeyAuthenticator.Hash(KeyB), 60);

    [Fact]
    public void Matches_the_site_whose_key_hash_equals_the_hash_of_the_presented_key()
    {
        var authenticator = new ApiKeyAuthenticator([SiteA(), SiteB()]);

        Assert.Equal("site-a", authenticator.Authenticate(KeyA)?.Id);
        Assert.Equal("site-b", authenticator.Authenticate(KeyB)?.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-known-key")]
    public void A_missing_empty_or_unknown_key_matches_no_site(string? key)
    {
        var authenticator = new ApiKeyAuthenticator([SiteA(), SiteB()]);

        Assert.Null(authenticator.Authenticate(key));
    }

    [Fact]
    public void The_configured_hash_matches_in_upper_or_lower_case()
    {
        var upper = ApiKeyAuthenticator.Hash(KeyA).ToUpperInvariant();

        var authenticator = new ApiKeyAuthenticator([SiteA(upper)]);

        Assert.Equal("site-a", authenticator.Authenticate(KeyA)?.Id);
    }

    [Fact]
    public void Rejects_duplicate_site_ids()
    {
        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([SiteA(), SiteA(ApiKeyAuthenticator.Hash("other"))]));
    }

    [Fact]
    public void Rejects_duplicate_key_hashes()
    {
        var clone = new Site("site-c", "Site C", null, ApiKeyAuthenticator.Hash(KeyA), 60);

        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([SiteA(), clone]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zz00000000000000000000000000000000000000000000000000000000000000")]
    public void Rejects_a_hash_that_is_not_64_hex_characters(string hash)
    {
        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([SiteA(hash)]));
    }

    [Fact]
    public void Rejects_a_rate_limit_below_one()
    {
        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([SiteA(rate: 0)]));
    }

    [Fact]
    public void Hashing_is_plain_lowercase_sha256_hex()
    {
        // printf %s abc | sha256sum
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ApiKeyAuthenticator.Hash("abc"));
    }
}
