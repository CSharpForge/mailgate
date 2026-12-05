using System.Net;
using Mailgate.Core.Access;

namespace Mailgate.Core.Tests.Access;

public class NetworkAllowListTests
{
    private static NetworkAllowList Default => NetworkAllowList.PrivateAndLoopback;

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.255")]
    [InlineData("::1")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.10")]
    [InlineData("192.168.255.255")]
    [InlineData("169.254.10.10")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("fe80::1")]
    public void The_default_list_allows_loopback_link_local_and_private_addresses(string address)
    {
        Assert.True(Default.Contains(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("203.0.113.5")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("11.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData("2606:4700::1111")]
    public void The_default_list_refuses_everything_else(string address)
    {
        Assert.False(Default.Contains(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("::ffff:192.168.1.10", true)]
    [InlineData("::ffff:10.1.2.3", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:203.0.113.5", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void An_ipv4_address_in_ipv6_form_is_treated_as_the_ipv4_address(string address, bool allowed)
    {
        Assert.Equal(allowed, Default.Contains(IPAddress.Parse(address)));
    }

    [Fact]
    public void Configured_ranges_and_single_addresses_replace_the_defaults()
    {
        var list = NetworkAllowList.Parse(["203.0.113.0/24", "198.51.100.7", "2001:db8::/32", "  100.64.0.0/10  "], "Mailgate:Access:AllowedNetworks");

        Assert.True(list.Contains(IPAddress.Parse("203.0.113.200")));
        Assert.True(list.Contains(IPAddress.Parse("198.51.100.7")));
        Assert.False(list.Contains(IPAddress.Parse("198.51.100.8")));
        Assert.True(list.Contains(IPAddress.Parse("2001:db8:ffff::1")));
        Assert.True(list.Contains(IPAddress.Parse("100.100.1.1")));
        Assert.False(list.Contains(IPAddress.Parse("192.168.1.1")), "the private defaults no longer apply once a list is given");
        Assert.False(list.Contains(IPAddress.Parse("203.0.114.1")));
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("300.1.1.1")]
    [InlineData("10.0.0.0/abc")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("10.0.0.1/8/8")]
    public void An_invalid_entry_is_refused_naming_the_setting_and_the_entry(string entry)
    {
        var error = Assert.Throws<ArgumentException>(() => NetworkAllowList.Parse(["192.168.0.0/16", entry], "Mailgate:Access:AllowedNetworks"));

        Assert.Contains("Mailgate:Access:AllowedNetworks", error.Message);
        Assert.Contains(entry.Trim(), error.Message);
    }

    [Fact]
    public void An_empty_list_allows_nobody()
    {
        var list = NetworkAllowList.Parse([], "Mailgate:Access:TrustedProxies");

        Assert.False(list.Contains(IPAddress.Loopback));
        Assert.Empty(list.Networks);
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    public void A_list_that_includes_everything_says_so(string everything)
    {
        var open = NetworkAllowList.Parse(["10.0.0.0/8", everything], "Mailgate:Access:AllowedNetworks");

        Assert.True(open.OpensToEveryone);
        Assert.False(Default.OpensToEveryone);
        Assert.False(NetworkAllowList.Parse(["10.0.0.0/8"], "Mailgate:Access:AllowedNetworks").OpensToEveryone);
    }
}
