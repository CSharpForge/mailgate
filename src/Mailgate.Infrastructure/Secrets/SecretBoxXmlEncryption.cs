using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgate.Infrastructure.Secrets;

/// <summary>
/// Encrypts each Data Protection key with the secrets key before it is stored (admin.md ADM-074), through the documented extension point
/// for key encryption at rest. The stored element holds only the ciphertext.
/// </summary>
public sealed class SecretBoxXmlEncryptor(SecretBox secrets) : IXmlEncryptor
{
    public const string Context = "dataprotection:key";
    public static readonly XName Element = "mailgateEncryptedKey";

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        ArgumentNullException.ThrowIfNull(plaintextElement);
        var ciphertext = secrets.Protect(plaintextElement.ToString(SaveOptions.DisableFormatting), Context);
        return new EncryptedXmlInfo(new XElement(Element, ciphertext), typeof(SecretBoxXmlDecryptor));
    }
}

/// <summary>
/// Decrypts a key stored by <see cref="SecretBoxXmlEncryptor"/>. Data Protection creates it by type name with the application's services. A
/// key made under another secrets key cannot be read: Data Protection then leaves it unused and makes a new one.
/// </summary>
public sealed class SecretBoxXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement)
    {
        ArgumentNullException.ThrowIfNull(encryptedElement);
        var secrets = services.GetRequiredService<SecretBox>();
        if (!secrets.TryUnprotect(encryptedElement.Value, SecretBoxXmlEncryptor.Context, out var xml))
        {
            throw new CryptographicException("A stored sign-in key cannot be decrypted with the current secrets key.");
        }

        return XElement.Parse(xml);
    }
}
