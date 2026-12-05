namespace Mailgate.Core.Delivery;

public static class ProviderMessageIds
{
    /// <summary>Providers format the same id differently (with or without angle brackets), so ids are stored and looked up in one form.</summary>
    public static string? Normalize(string? id)
    {
        var cleaned = id?.Trim().Trim('<', '>').Trim();
        return string.IsNullOrEmpty(cleaned) ? null : cleaned;
    }
}
