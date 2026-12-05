namespace Mailgate.Core.Admin;

/// <summary>
/// One line of the audit log: when, what, to what and from where. Never holds a key, hash, password, code or message content.
/// Build it with <see cref="Create"/>, which cuts values to the column sizes and removes control characters.
/// </summary>
public sealed record AuditEntry(DateTimeOffset At, string Action, string? Target, string? Address)
{
    public const int MaxActionLength = 64;
    public const int MaxTargetLength = 200;
    public const int MaxAddressLength = 64;

    public static AuditEntry Create(DateTimeOffset at, string action, string? target, string? address)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new ArgumentException("An audit entry needs an action.", nameof(action));
        }

        return new AuditEntry(
            at,
            Clean(action, MaxActionLength)!,
            Clean(target, MaxTargetLength),
            Clean(address, MaxAddressLength));
    }

    private static string? Clean(string? value, int maxLength)
    {
        if (value is null)
        {
            return null;
        }

        var cleaned = new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return cleaned.Length > maxLength ? cleaned[..maxLength] : cleaned;
    }
}
