using System.Net;
using System.Net.Sockets;

namespace Mailgate.Core.Access;

/// <summary>A set of IP networks. Used for "who may call the API" and "which proxy may I believe". See docs/specs/access.md.</summary>
public sealed class NetworkAllowList
{
    private static readonly string[] PrivateRanges =
    [
        "127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "fc00::/7", "fe80::/10",
    ];

    private readonly List<IPNetwork> _networks;

    private NetworkAllowList(List<IPNetwork> networks) => _networks = networks;

    /// <summary>The default: this machine and private networks, nothing on the public internet.</summary>
    public static NetworkAllowList PrivateAndLoopback { get; } = Parse(PrivateRanges, "the default networks");

    public IReadOnlyList<IPNetwork> Networks => _networks;

    /// <summary>True when the list includes every address (a /0 range), which means no network check at all.</summary>
    public bool OpensToEveryone => _networks.Any(n => n.PrefixLength == 0);

    /// <summary>Each entry is an address (192.168.1.5) or a range (192.168.0.0/16), IPv4 or IPv6. An invalid entry throws, naming the setting.</summary>
    public static NetworkAllowList Parse(IEnumerable<string> entries, string settingName)
    {
        var networks = new List<IPNetwork>();
        foreach (var entry in entries)
        {
            networks.Add(ParseOne(entry, settingName));
        }

        return new NetworkAllowList(networks);
    }

    public bool Contains(IPAddress address)
    {
        // Kestrel may report an IPv4 caller as ::ffff:a.b.c.d; it must be judged as the IPv4 address.
        var normalised = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return _networks.Any(n => n.Contains(normalised));
    }

    private static IPNetwork ParseOne(string? entry, string settingName)
    {
        var text = entry?.Trim() ?? string.Empty;
        var problem = new ArgumentException(
            $"{settingName} contains an invalid network '{text}'. Use an address like 192.168.1.5 or a range like 192.168.0.0/16.");

        var parts = text.Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address))
        {
            throw problem;
        }

        var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = maxPrefix;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > maxPrefix))
        {
            throw problem;
        }

        return new IPNetwork(Mask(address, prefix), prefix);
    }

    /// <summary>Clears the bits after the prefix, so "10.1.2.3/8" means "10.0.0.0/8" instead of being an error.</summary>
    private static IPAddress Mask(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        }

        return new IPAddress(bytes);
    }
}
