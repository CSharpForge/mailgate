using System.Security.Cryptography;
using System.Text;

namespace Mailgate.Core.Admin;

/// <summary>
/// The one-time code that guards the first-run setup page. It is random, held in memory only (never stored), replaced by a new one at
/// every start, and dead once revoked. See docs/specs/admin.md ADM-056 and ADM-057.
/// </summary>
public sealed class SetupCodeVault
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int ByteCount = 20; // 160 bits, 32 base-32 characters
    private readonly object _gate = new();
    private byte[]? _current;

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _current is not null;
            }
        }
    }

    /// <summary>Makes a new code (replacing any old one) and returns it in groups of four for reading, like ABCD-EFGH-....</summary>
    public string Issue()
    {
        var random = RandomNumberGenerator.GetBytes(ByteCount);
        var chars = new StringBuilder();
        var buffer = 0;
        var bits = 0;
        foreach (var b in random)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                chars.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        var plain = chars.ToString();
        lock (_gate)
        {
            _current = Encoding.ASCII.GetBytes(plain);
        }

        return string.Join('-', Enumerable.Range(0, plain.Length / 4).Select(i => plain.Substring(i * 4, 4)));
    }

    /// <summary>True when the typed text is the current code. Case, dashes and spaces do not matter. Compared in constant time.</summary>
    public bool Verify(string? typed)
    {
        byte[]? current;
        lock (_gate)
        {
            current = _current;
        }

        if (current is null || string.IsNullOrWhiteSpace(typed))
        {
            return false;
        }

        var normalised = new string(typed.Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(normalised), current);
    }

    public void Revoke()
    {
        lock (_gate)
        {
            _current = null;
        }
    }
}
