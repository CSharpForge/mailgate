using Mailgate.Core.Access;

namespace Mailgate.Core.Sites;

/// <summary>
/// One of the owner's websites that sends email. Only a hash of its API key is kept. When AllowedNetworks is set, the key only works
/// from those networks, so a leaked key is useless anywhere else.
/// </summary>
public sealed record Site(
    string Id,
    string DisplayName,
    string? ReplyTo,
    string ApiKeySha256,
    int RatePerMinute,
    NetworkAllowList? AllowedNetworks = null);
