namespace Mailgate.Core.Providers;

/// <summary>The outcome of reading a list of sending domains: the clean list, or the reason it was refused.</summary>
public sealed record SendingDomainsResult(IReadOnlyList<string> Domains, string? Error);

/// <summary>
/// The domains a provider has verified and may send for (provider-setup.md PRV-017), and the check rotation makes with them
/// (provider-rotation.md ROT-015). An empty list means the provider sends for no domain: it is kept for later use.
/// </summary>
public static class SendingDomains
{
    public const int MaxDomains = 50;

    /// <summary>PRV-028: how many providers may list one domain (the owner's choice).</summary>
    public const int MaxProvidersPerDomain = 2;
    public const int MaxDomainLength = 253;
    public const int MaxLabelLength = 63;

    /// <summary>
    /// Reads what the owner typed: entries separated by commas, semicolons, spaces or line breaks, lower-cased, repeats dropped.
    /// Each must be a domain name of at least two labels of letters, digits and inner hyphens.
    /// </summary>
    public static SendingDomainsResult Parse(string? text)
    {
        var entries = (text ?? string.Empty)
            .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (entries.Count > MaxDomains)
        {
            return new SendingDomainsResult([], $"At most {MaxDomains} domains.");
        }

        var bad = entries.FirstOrDefault(e => !IsDomainName(e));
        return bad is null
            ? new SendingDomainsResult(entries, null)
            : new SendingDomainsResult([], $"'{bad}' is not a domain name such as example.com (no address, wildcard or underscore).");
    }

    /// <summary>The part after the last '@', lower-cased; null when there is none.</summary>
    public static string? DomainOf(string? address)
    {
        var at = address?.LastIndexOf('@') ?? -1;
        return at < 0 || at == address!.Length - 1 ? null : address[(at + 1)..].ToLowerInvariant();
    }

    /// <summary>True when a provider with these domains may send from <paramref name="fromAddress"/>: it lists that exact domain.</summary>
    public static bool Allows(IReadOnlyList<string>? domains, string? fromAddress)
    {
        if (domains is null || domains.Count == 0)
        {
            return false;
        }

        var domain = DomainOf(fromAddress);
        return domain is not null && domains.Contains(domain, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsDomainName(string value)
    {
        if (value.Length is 0 or > MaxDomainLength)
        {
            return false;
        }

        var labels = value.Split('.');
        return labels.Length >= 2 && labels.All(IsLabel);
    }

    private static bool IsLabel(string label) =>
        label.Length is > 0 and <= MaxLabelLength
        && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
        && label[0] != '-'
        && label[^1] != '-';
}
