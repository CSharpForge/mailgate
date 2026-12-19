using Mailgate.Core.Domains;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;

namespace Mailgate.Core.Providers;

/// <summary>
/// One value an adapter needs, as the admin page asks for it. A secret field is typed into a password input and never shown again.
/// A field with choices accepts only one of them (compared without regard to case, stored as written here). An optional field may be left
/// empty (PRV-020); then it is not stored.
/// </summary>
public sealed record ProviderField(string Key, string Label, bool Secret, string? Hint = null, IReadOnlyList<string>? Choices = null, bool Optional = false);

/// <summary>
/// A provider type mailgate can send through (Brevo, Resend, ...). It describes itself, so the admin page, the store and rotation work
/// for any adapter without knowing it: adding a provider means adding an adapter (docs/specs/provider-setup.md).
/// </summary>
public interface IProviderAdapter
{
    /// <summary>The provider's name in rotation, usage counts, messages and the webhook URL, for example <c>brevo</c>.</summary>
    string Name { get; }

    /// <summary>The name shown to the owner, for example <c>Brevo</c>.</summary>
    string DisplayName { get; }

    IReadOnlyList<ProviderField> Fields { get; }

    /// <summary>The free quota documented in the adapter's spec, offered when the provider is added.</summary>
    QuotaPolicy SuggestedQuota { get; }

    /// <summary>False when the provider has no webhooks mailgate can use (then no webhook secret is asked for).</summary>
    bool HasWebhooks { get; }

    /// <summary>What the webhook secret is at this provider, shown next to the field.</summary>
    string? WebhookSecretHint { get; }

    /// <summary>
    /// Builds the sender. It sends from each message's From address, which is its site's (PRV-018). Throws <see cref="ArgumentException"/>,
    /// with a message for the owner, when a value is not acceptable.
    /// </summary>
    IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values);

    /// <summary>Builds the webhook receiver. Throws <see cref="ArgumentException"/> when the secret is not acceptable.</summary>
    IWebhookReceiver CreateReceiver(string secret);

    /// <summary>True when the adapter can set up sending domains through the provider's API (domains.md).</summary>
    bool CanSetUpDomains => false;

    /// <summary>
    /// Builds the domain setup from the stored values; null when the adapter cannot set up domains or a value it needs (the domain setup key)
    /// is not stored.
    /// </summary>
    IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) => null;

    /// <summary>
    /// Checks the keys with the provider by read-only requests, sending nothing and changing nothing (PRV-021). Never throws, except when the
    /// caller cancels. By default the adapter has no such check.
    /// </summary>
    Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default) => Task.FromResult(KeyCheck.Unsupported);
}

/// <summary>
/// What is stored for a provider to be added or changed (plain values; the store encrypts them). <see cref="Domains"/> are the sending
/// domains it may send for (PRV-017, not secret); null or empty means none: the provider is kept for later use.
/// </summary>
public sealed record ProviderSettings(
    string Name,
    QuotaPolicy Quota,
    IReadOnlyDictionary<string, string> Values,
    string? WebhookSecret,
    IReadOnlyList<string>? Domains = null);

/// <summary>
/// A stored provider, decrypted. When its values cannot be decrypted (the secrets key changed, the row was altered)
/// <see cref="Readable"/> is false and <see cref="Values"/> and <see cref="WebhookSecret"/> are null.
/// </summary>
public sealed record StoredProvider(
    string Name,
    int Position,
    QuotaPolicy Quota,
    IReadOnlyDictionary<string, string>? Values,
    string? WebhookSecret,
    bool Readable,
    IReadOnlyList<string>? Domains = null);

/// <summary>Where the providers live (the database). Lists are in rotation order.</summary>
public interface IProviderStore
{
    Task<IReadOnlyList<StoredProvider>> ListAsync(CancellationToken ct = default);

    /// <summary>Adds the provider last in the order. False when a provider of that name exists already.</summary>
    Task<bool> AddAsync(ProviderSettings provider, CancellationToken ct = default);

    Task UpdateAsync(ProviderSettings provider, CancellationToken ct = default);

    Task RemoveAsync(string name, CancellationToken ct = default);

    /// <summary>Stores the order: every stored name, first to last.</summary>
    Task SetOrderAsync(IReadOnlyList<string> names, CancellationToken ct = default);

}
