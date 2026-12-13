using Mailgate.Core.Access;

namespace Mailgate.Core.Sites;

/// <summary>
/// A site as it is stored: the same settings as <see cref="Site"/>, with the networks as the owner wrote them (so they can be shown
/// and edited again) and the times the site and its key were created. Never holds a key, only its hash.
/// </summary>
public sealed record SiteRecord(
    string Id,
    string DisplayName,
    string? ReplyTo,
    string ApiKeySha256,
    int RatePerMinute,
    IReadOnlyList<string> AllowedNetworks,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset KeyCreatedAt,
    string? FromAddress = null)
{
    /// <summary>The site to authenticate with. An invalid network throws, naming the site and the entry.</summary>
    public Site ToSite() => new(
        Id,
        DisplayName,
        ReplyTo,
        ApiKeySha256,
        RatePerMinute,
        AllowedNetworks.Count == 0 ? null : NetworkAllowList.Parse(AllowedNetworks, $"Site '{Id}' AllowedNetworks"),
        Enabled,
        FromAddress);
}
