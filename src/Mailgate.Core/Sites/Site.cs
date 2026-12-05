namespace Mailgate.Core.Sites;

/// <summary>One of the owner's websites that sends email. Only a hash of its API key is kept.</summary>
public sealed record Site(string Id, string DisplayName, string? ReplyTo, string ApiKeySha256, int RatePerMinute);
