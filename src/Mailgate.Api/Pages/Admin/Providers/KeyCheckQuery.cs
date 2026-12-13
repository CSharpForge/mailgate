using Mailgate.Core.Providers;

namespace Mailgate.Api.Pages.Admin.Providers;

/// <summary>Carries what the key check found (PRV-021) through the redirect after saving, as a fixed word, and says it on the Providers page.</summary>
public static class KeyCheckQuery
{
    public static string For(KeyCheck? check) => check?.Outcome switch
    {
        KeyCheckOutcome.Works => "&keys=works",
        KeyCheckOutcome.Unreachable => "&keys=unchecked",
        KeyCheckOutcome.Unsupported => "&keys=uncheckable",
        _ => string.Empty,
    };

    public static string? Describe(string? keys) => keys switch
    {
        "works" => "Its keys were checked with the provider and work.",
        "unchecked" => "Its keys could not be checked just now (the provider could not be reached or gave an unclear answer); they were saved anyway.",
        "uncheckable" => "Mailgate cannot check this provider's sending key; the first email will show whether it works.",
        _ => null,
    };
}
