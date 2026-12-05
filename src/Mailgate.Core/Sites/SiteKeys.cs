using System.Security.Cryptography;

namespace Mailgate.Core.Sites;

/// <summary>Makes site API keys: 256 random bits as 64 lower-case hex characters, like `openssl rand -hex 32`.</summary>
public static class SiteKeys
{
    public static string Generate() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
