using System.Security.Cryptography;
using System.Text;

namespace Mailgate.Infrastructure.Secrets;

/// <summary>
/// Encrypts the secrets mailgate keeps in its database (provider credentials and webhook secrets, PRV-012) with AES-256-GCM from .NET's
/// own cryptography. The key comes from <c>Mailgate:Secrets:Key</c> (64 hex characters) and never touches the database. Every value gets a
/// fresh random nonce, and a context (such as the provider's name) is bound to it as associated data, so a value copied to another place
/// does not decrypt there. Format: <c>v1.</c> followed by base64 of nonce (12 bytes), tag (16 bytes) and ciphertext.
/// </summary>
public sealed class SecretBox
{
    public const string SettingName = "Mailgate:Secrets:Key";

    private const string Version = "v1.";
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly byte[] _key;

    public SecretBox(string? hexKey)
    {
        var trimmed = (hexKey ?? string.Empty).Trim();
        if (trimmed.Length != KeyBytes * 2 || !trimmed.All(char.IsAsciiHexDigit))
        {
            throw new InvalidOperationException(
                $"{SettingName} must be set to 64 hexadecimal characters (32 random bytes; make one with: openssl rand -hex 32). " +
                "It encrypts the provider keys stored in the database.");
        }

        _key = Convert.FromHexString(trimmed);
    }

    public string Protect(string plaintext, string context)
    {
        var data = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[NonceBytes + TagBytes + data.Length];
        var nonce = output.AsSpan(0, NonceBytes);
        var tag = output.AsSpan(NonceBytes, TagBytes);
        var cipher = output.AsSpan(NonceBytes + TagBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(_key, TagBytes);
        aes.Encrypt(nonce, data, cipher, tag, Associated(context));
        CryptographicOperations.ZeroMemory(data);
        return Version + Convert.ToBase64String(output);
    }

    /// <summary>False, with no detail, when the value is malformed, was made with another key, or belongs to another context.</summary>
    public bool TryUnprotect(string? protectedValue, string context, out string plaintext)
    {
        plaintext = string.Empty;
        if (protectedValue is null || !protectedValue.StartsWith(Version, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] input;
        try
        {
            input = Convert.FromBase64String(protectedValue[Version.Length..]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (input.Length < NonceBytes + TagBytes)
        {
            return false;
        }

        var data = new byte[input.Length - NonceBytes - TagBytes];
        try
        {
            using var aes = new AesGcm(_key, TagBytes);
            aes.Decrypt(input.AsSpan(0, NonceBytes), input.AsSpan(NonceBytes + TagBytes), input.AsSpan(NonceBytes, TagBytes), data, Associated(context));
        }
        catch (CryptographicException)
        {
            return false;
        }

        plaintext = Encoding.UTF8.GetString(data);
        CryptographicOperations.ZeroMemory(data);
        return true;
    }

    private static byte[] Associated(string context) => Encoding.UTF8.GetBytes("mailgate:" + context);
}
