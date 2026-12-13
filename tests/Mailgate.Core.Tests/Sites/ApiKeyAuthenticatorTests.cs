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
    public void A_disabled_site_never_matches_but_still_takes_part_in_the_uniqueness_rules()
    {
        var disabled = SiteA() with { Enabled = false };

        var authenticator = new ApiKeyAuthenticator([disabled, SiteB()]);

        Assert.Null(authenticator.Authenticate(KeyA));
        Assert.Equal("site-b", authenticator.Authenticate(KeyB)?.Id);
        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([disabled, SiteA()]));
        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator(
            [disabled, new Site("site-c", "Site C", null, ApiKeyAuthenticator.Hash(KeyA), 60)]));
    }

    [Fact]
    public void Accepts_fields_at_their_limits()
    {
        var site = new Site(new string('i', 100), new string('n', 200), new string('r', 300) + "@example.test", ApiKeyAuthenticator.Hash(KeyA), 60);

        _ = new ApiKeyAuthenticator([site]);
    }

    [Fact]
    public void Rejects_an_id_longer_than_100_characters()
    {
        var site = new Site(new string('i', 101), "Site A", null, ApiKeyAuthenticator.Hash(KeyA), 60);

        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([site]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_a_blank_display_name(string name)
    {
        var site = new Site("site-a", name, null, ApiKeyAuthenticator.Hash(KeyA), 60);

        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([site]));
    }

    [Fact]
    public void Rejects_a_display_name_longer_than_200_characters()
    {
        var site = new Site("site-a", new string('n', 201), null, ApiKeyAuthenticator.Hash(KeyA), 60);

        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([site]));
    }

    [Fact]
    public void Rejects_a_reply_to_longer_than_320_characters()
    {
        var site = new Site("site-a", "Site A", new string('r', 321), ApiKeyAuthenticator.Hash(KeyA), 60);

        Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([site]));
    }

    [Fact]
    public void Hashing_is_plain_lowercase_sha256_hex()
    {
        // printf %s abc | sha256sum
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ApiKeyAuthenticator.Hash("abc"));
    }


    // SIT-010: a stored site with a From address that is not one plain address stops the load.
    [Theory]
    [InlineData("not-an-address")]
    [InlineData("Name <a@example.test>")]
    public void Rejects_a_site_whose_from_address_is_not_one_plain_address(string from)
    {
        var site = new Site("site-a", "Site A", null, ApiKeyAuthenticator.Hash(KeyA), 60, FromAddress: from);

        var error = Assert.Throws<ArgumentException>(() => new ApiKeyAuthenticator([site]));
        Assert.Contains("site-a", error.Message);
    }

    [Fact]
    public void Accepts_a_site_with_its_own_from_address()
    {
        var site = new Site("site-a", "Site A", null, ApiKeyAuthenticator.Hash(KeyA), 60, FromAddress: "support@alpha-site.test");

        Assert.Equal("support@alpha-site.test", new ApiKeyAuthenticator([site]).Authenticate(KeyA)?.FromAddress);
    }
}
