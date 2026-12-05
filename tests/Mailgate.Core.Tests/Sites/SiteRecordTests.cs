using Mailgate.Core.Sites;

namespace Mailgate.Core.Tests.Sites;

public class SiteRecordTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static SiteRecord Record(string id = "site-a", IReadOnlyList<string>? networks = null, bool enabled = true) =>
        new(id, "Site A", "reply@example.test", ApiKeyAuthenticator.Hash("key-a"), 60, networks ?? [], enabled, Now, Now);

    [Fact]
    public void Becomes_a_site_with_the_same_settings()
    {
        var site = Record(networks: ["192.168.0.50", "10.0.0.0/8"]).ToSite();

        Assert.Equal("site-a", site.Id);
        Assert.Equal("Site A", site.DisplayName);
        Assert.Equal("reply@example.test", site.ReplyTo);
        Assert.Equal(ApiKeyAuthenticator.Hash("key-a"), site.ApiKeySha256);
        Assert.Equal(60, site.RatePerMinute);
        Assert.True(site.Enabled);
        Assert.Equal(2, site.AllowedNetworks!.Networks.Count);
    }

    [Fact]
    public void A_site_with_no_networks_has_no_network_binding()
    {
        Assert.Null(Record(networks: []).ToSite().AllowedNetworks);
    }

    [Fact]
    public void A_disabled_record_becomes_a_disabled_site()
    {
        Assert.False(Record(enabled: false).ToSite().Enabled);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/33")]
    public void An_invalid_network_is_refused_naming_the_site_and_the_entry(string entry)
    {
        var error = Assert.Throws<ArgumentException>(() => Record("site-bound", [entry]).ToSite());

        Assert.Contains("site-bound", error.Message);
        Assert.Contains("AllowedNetworks", error.Message);
        Assert.Contains(entry, error.Message);
    }
}
