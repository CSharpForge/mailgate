using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mailgate.Core.Sites;

/// <summary>Finds the site that owns an API key by comparing SHA-256 hashes in constant time.</summary>
public sealed partial class ApiKeyAuthenticator
{
    private readonly IReadOnlyList<(Site Site, byte[] Hash)> _sites;

    public ApiKeyAuthenticator(IEnumerable<Site> sites)
    {
        var list = sites.ToList();

        foreach (var site in list)
        {
            if (string.IsNullOrWhiteSpace(site.Id))
            {
                throw new ArgumentException("A site needs an id.", nameof(sites));
            }

            if (!HexHash().IsMatch(site.ApiKeySha256 ?? string.Empty))
            {
                throw new ArgumentException($"Site '{site.Id}': the key hash must be 64 hex characters.", nameof(sites));
            }

            if (site.RatePerMinute < 1)
            {
                throw new ArgumentException($"Site '{site.Id}': the rate limit must be at least 1 per minute.", nameof(sites));
            }
        }

        if (list.Select(s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Count)
        {
            throw new ArgumentException("Site ids must be unique.", nameof(sites));
        }

        if (list.Select(s => s.ApiKeySha256.ToLowerInvariant()).Distinct().Count() != list.Count)
        {
            throw new ArgumentException("Two sites share the same API key hash.", nameof(sites));
        }

        _sites = list.Select(s => (s, Convert.FromHexString(s.ApiKeySha256))).ToList();
    }

    /// <summary>Lowercase hex SHA-256 of the key. Used to produce the value stored in configuration.</summary>
    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public Site? Authenticate(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        Site? match = null;

        // Check every site, without stopping early, so timing does not reveal which entry matched.
        foreach (var (site, hash) in _sites)
        {
            if (CryptographicOperations.FixedTimeEquals(presented, hash))
            {
                match = site;
            }
        }

        return match;
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex HexHash();
}
