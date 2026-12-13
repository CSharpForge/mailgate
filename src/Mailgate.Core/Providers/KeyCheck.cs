namespace Mailgate.Core.Providers;

/// <summary>What checking a provider's keys with the provider found (provider-setup.md PRV-021).</summary>
public enum KeyCheckOutcome
{
    /// <summary>The provider accepted every key it was asked about.</summary>
    Works,

    /// <summary>The provider refused a key; <see cref="KeyCheck.Field"/> names it.</summary>
    Refused,

    /// <summary>The provider could not be reached, or answered in a way that proves nothing.</summary>
    Unreachable,

    /// <summary>The adapter has no read-only request that proves its keys.</summary>
    Unsupported,
}

/// <summary>The result of a key check. The message is for the owner and never contains a key.</summary>
public sealed record KeyCheck(KeyCheckOutcome Outcome, string? Field = null, string? Message = null)
{
    public static KeyCheck Works { get; } = new(KeyCheckOutcome.Works);

    public static KeyCheck Unsupported { get; } = new(KeyCheckOutcome.Unsupported);

    public static KeyCheck Refused(string field, string message) => new(KeyCheckOutcome.Refused, field, message);

    public static KeyCheck Unreachable(string message) => new(KeyCheckOutcome.Unreachable, null, message);

    /// <summary>Several checks as one: the first refusal, else unreachable, else unsupported, else works.</summary>
    public static KeyCheck Combine(params KeyCheck[] checks) =>
        checks.FirstOrDefault(c => c.Outcome == KeyCheckOutcome.Refused)
        ?? checks.FirstOrDefault(c => c.Outcome == KeyCheckOutcome.Unreachable)
        ?? checks.FirstOrDefault(c => c.Outcome == KeyCheckOutcome.Unsupported)
        ?? Works;
}
