using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;
using Microsoft.AspNetCore.Http;

namespace Mailgate.Api.Pages.Admin.Providers;

/// <summary>
/// What the provider form shows: the adapter's fields, what was typed (never a secret), and on an edit which secrets are stored. Secret fields
/// are always rendered empty (PRV-015).
/// </summary>
public sealed record ProviderFormView(
    IProviderAdapter Adapter,
    IReadOnlyDictionary<string, string?> Values,
    string? Limit,
    string? Window,
    bool Editing,
    bool SecretsStored,
    bool WebhookSecretStored,
    IReadOnlyDictionary<string, string> Errors)
{
    /// <summary>The sending domains as typed or stored, one per line (PRV-017); empty for any domain.</summary>
    public string? Domains { get; init; }

    /// <summary>The secret fields that have a stored value (an optional one may have none, PRV-020).</summary>
    public IReadOnlySet<string> StoredSecrets { get; init; } = new HashSet<string>();

    public static ProviderFormView Blank(IProviderAdapter adapter) => new(
        adapter,
        adapter.Fields.Where(f => !f.Secret).ToDictionary(f => f.Key, f => f.Choices?.FirstOrDefault()),
        adapter.SuggestedQuota.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        adapter.SuggestedQuota.Window.ToString(),
        Editing: false,
        SecretsStored: false,
        WebhookSecretStored: false,
        new Dictionary<string, string>());

    public static ProviderFormView From(IProviderAdapter adapter, StoredProvider stored) => new(
        adapter,
        adapter.Fields.Where(f => !f.Secret).ToDictionary(f => f.Key, f => stored.Values?.GetValueOrDefault(f.Key)),
        stored.Quota.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        stored.Quota.Window.ToString(),
        Editing: true,
        SecretsStored: stored.Readable,
        WebhookSecretStored: stored.Readable && stored.WebhookSecret is not null,
        new Dictionary<string, string>())
    {
        Domains = string.Join('\n', stored.Domains ?? []),
        StoredSecrets = stored is { Readable: true, Values: not null }
            ? adapter.Fields.Where(f => f.Secret && stored.Values.ContainsKey(f.Key)).Select(f => f.Key).ToHashSet()
            : new HashSet<string>(),
    };

    /// <summary>The adapter's fields as posted, keyed by field key.</summary>
    public static ProviderForm Read(IProviderAdapter adapter, IFormCollection form) => new(
        adapter.Fields.ToDictionary(f => f.Key, f => (string?)form[f.Key].FirstOrDefault()),
        form["Limit"].FirstOrDefault(),
        form["Window"].FirstOrDefault(),
        form["WebhookSecret"].FirstOrDefault(),
        form["RemoveWebhookSecret"].FirstOrDefault() == "yes",
        form["Domains"].FirstOrDefault());

    /// <summary>The same form shown again after a refusal: typed values kept, secrets dropped.</summary>
    public ProviderFormView Again(ProviderForm typed, IReadOnlyDictionary<string, string> errors) => this with
    {
        Values = Adapter.Fields.Where(f => !f.Secret).ToDictionary(f => f.Key, f => typed.Values.GetValueOrDefault(f.Key)),
        Limit = typed.Limit,
        Window = typed.Window,
        Domains = typed.Domains,
        Errors = errors,
    };

    public static IReadOnlyList<string> Windows { get; } = Enum.GetNames<QuotaWindow>();
}
