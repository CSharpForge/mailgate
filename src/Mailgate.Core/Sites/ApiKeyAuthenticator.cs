using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mailgate.Core.Sites;

/// <summary>
/// Finds the site that owns an API key by comparing SHA-256 hashes in constant time, and checks the rules every site must meet
/// (ids, key hashes, rate limits, field lengths). A disabled site never matches but still counts for the uniqueness rules.
/// </summary>
public sealed partial class ApiKeyAuthenticator
{
    public const int MaxIdLength = 100;
    public const int MaxDisplayNameLength = 200;
    public const int MaxReplyToLength = 320;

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

            if (site.Id.Length > MaxIdLength)
            {
                throw new ArgumentException($"Site '{site.Id}': the id must be at most {MaxIdLength} characters.", nameof(sites));
            }

            if (string.IsNullOrWhiteSpace(site.DisplayName) || site.DisplayName.Length > MaxDisplayNameLength)
            {
                throw new ArgumentException(
                    $"Site '{site.Id}': the display name must be 1 to {MaxDisplayNameLength} characters and not blank.", nameof(sites));
            }

            if (site.ReplyTo is { Length: > MaxReplyToLength })
            {
                throw new ArgumentException($"Site '{site.Id}': the Reply-To must be at most {MaxReplyToLength} characters.", nameof(sites));
            }

            if (site.FromAddress is not null && !Submission.EmailAddressRules.IsPlainAddress(site.FromAddress))
            {
                throw new ArgumentException($"Site '{site.Id}': the From address must be one plain email address.", nameof(sites));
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

    /// <summary>How many sites were given, enabled or not.</summary>
    public int Count => _sites.Count;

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
            var equal = CryptographicOperations.FixedTimeEquals(presented, hash);
            if (equal && site.Enabled)
            {
                match = site;
            }
        }

        return match;
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex HexHash();
}
