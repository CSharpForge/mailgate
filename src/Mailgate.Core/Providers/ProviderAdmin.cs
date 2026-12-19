using System.Globalization;
using Mailgate.Core.Admin;
using Mailgate.Core.Rotation;
using Mailgate.Core.Submission;

namespace Mailgate.Core.Providers;

/// <summary>
/// What the owner typed into a provider form. Every value is raw text. <see cref="Values"/> is keyed by the adapter's field keys.
/// </summary>
public sealed record ProviderForm(
    IReadOnlyDictionary<string, string?> Values,
    string? Limit,
    string? Window,
    string? WebhookSecret,
    bool RemoveWebhookSecret = false,
    string? Domains = null);

/// <summary>The outcome of a change. Errors hold one message per field that was not acceptable; nothing was changed then.</summary>
public sealed record ProviderChange(bool Succeeded, IReadOnlyDictionary<string, string> Errors, bool NotFound = false)
{
    /// <summary>What checking the keys with the provider found (PRV-021); null when they were not checked (no key was typed).</summary>
    public KeyCheck? KeyCheck { get; init; }

    private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();

    public static ProviderChange Ok() => new(true, NoErrors);

    public static ProviderChange Ok(KeyCheck? check) => new(true, NoErrors) { KeyCheck = check };

    public static ProviderChange Refused(IReadOnlyDictionary<string, string> errors) => new(false, errors);

    public static ProviderChange Refused(string field, string message) => new(false, new Dictionary<string, string> { [field] = message });

    public static ProviderChange Missing() => new(false, NoErrors, NotFound: true);
}

/// <summary>
/// The providers, as the admin interface changes them (docs/specs/provider-setup.md). Every change is checked first,
/// then stored, then the roster is rebuilt so it applies to the next send (PRV-010), then recorded in the audit log with the provider name
/// as target and never a secret (PRV-015).
/// </summary>
public sealed class ProviderAdmin(IProviderStore store, ProviderRoster roster, IEnumerable<IProviderAdapter> adapters, IAuditLog audit, TimeProvider time)
{
    public const int MaxLimit = 10_000_000;
    public const int MaxValueLength = 1000;

    private readonly IReadOnlyList<IProviderAdapter> _adapters = adapters.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<IProviderAdapter> Adapters => _adapters;

    public IProviderAdapter? FindAdapter(string? name) =>
        _adapters.FirstOrDefault(a => string.Equals(a.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Provider types that can still be added (PRV-005).</summary>
    public async Task<IReadOnlyList<IProviderAdapter>> AvailableAsync(CancellationToken ct = default)
    {
        var stored = await store.ListAsync(ct);
        return _adapters.Where(a => !stored.Any(s => string.Equals(s.Name, a.Name, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public async Task<StoredProvider?> FindAsync(string? name, CancellationToken ct = default) =>
        (await store.ListAsync(ct)).FirstOrDefault(p => string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    public async Task<ProviderChange> AddAsync(string? type, ProviderForm form, string caller, CancellationToken ct = default)
    {
        var adapter = FindAdapter(type);
        if (adapter is null)
        {
            return ProviderChange.Refused("Type", "Choose a provider type from the list.");
        }

        if (await FindAsync(adapter.Name, ct) is not null)
        {
            return ProviderChange.Refused("Type", $"{adapter.DisplayName} is already set up. Edit it instead.");
        }

        var checkedForm = await CheckSharedDomainsAsync(Check(adapter, form, stored: null), adapter.Name, ct);
        if (checkedForm.Errors.Count > 0)
        {
            return ProviderChange.Refused(checkedForm.Errors);
        }

        var keys = await CheckKeysAsync(adapter, checkedForm.Values, ct);
        if (keys.Outcome == KeyCheckOutcome.Refused)
        {
            return ProviderChange.Refused(keys.Field ?? "Credentials", keys.Message ?? "The provider refused this key.");
        }

        if (!await store.AddAsync(
                new ProviderSettings(adapter.Name, checkedForm.Quota!, checkedForm.Values, checkedForm.WebhookSecret, checkedForm.Domains), ct))
        {
            return ProviderChange.Refused("Type", $"{adapter.DisplayName} is already set up. Edit it instead.");
        }

        await roster.RefreshAsync(ct);
        await Record("provider.added", adapter.Name, caller, ct);
        return ProviderChange.Ok(keys);
    }

    public async Task<ProviderChange> UpdateAsync(string? name, ProviderForm form, string caller, CancellationToken ct = default)
    {
        var stored = await FindAsync(name, ct);
        var adapter = FindAdapter(stored?.Name);
        if (stored is null || adapter is null)
        {
            return ProviderChange.Missing();
        }

        var checkedForm = await CheckSharedDomainsAsync(Check(adapter, form, stored), stored.Name, ct);
        if (checkedForm.Errors.Count > 0)
        {
            return ProviderChange.Refused(checkedForm.Errors);
        }

        // PRV-021: the keys are checked only when a credential was typed; changing only the limit or domains calls nobody.
        KeyCheck? keys = null;
        if (CredentialTyped(adapter, form, stored))
        {
            keys = await CheckKeysAsync(adapter, checkedForm.Values, ct);
            if (keys.Outcome == KeyCheckOutcome.Refused)
            {
                return ProviderChange.Refused(keys.Field ?? "Credentials", keys.Message ?? "The provider refused this key.");
            }
        }

        await store.UpdateAsync(
            new ProviderSettings(stored.Name, checkedForm.Quota!, checkedForm.Values, checkedForm.WebhookSecret, checkedForm.Domains), ct);
        await roster.RefreshAsync(ct);
        await Record("provider.updated", stored.Name, caller, ct);
        return ProviderChange.Ok(keys);
    }

    /// <summary>
    /// PRV-028: refuses a list of sending domains that would make a domain listed by more providers than
    /// <see cref="SendingDomains.MaxProvidersPerDomain"/>, naming the domain and the providers that list it.
    /// </summary>
    private async Task<CheckedForm> CheckSharedDomainsAsync(CheckedForm form, string provider, CancellationToken ct)
    {
        if (form.Errors.ContainsKey("Domains") || form.Domains.Count == 0)
        {
            return form;
        }

        var others = (await store.ListAsync(ct)).Where(p => !string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var domain in form.Domains)
        {
            var listing = others.Where(p => (p.Domains ?? []).Contains(domain, StringComparer.OrdinalIgnoreCase)).Select(p => p.Name).ToList();
            if (listing.Count >= SendingDomains.MaxProvidersPerDomain)
            {
                var errors = new Dictionary<string, string>(form.Errors)
                {
                    ["Domains"] = $"{domain} already has {SendingDomains.MaxProvidersPerDomain} providers ({string.Join(", ", listing)}): "
                        + $"a domain may have at most {SendingDomains.MaxProvidersPerDomain}. Remove it from one of them first.",
                };
                return form with { Errors = errors };
            }
        }

        return form;
    }

    /// <summary>Moves a provider one place earlier (<paramref name="up"/>) or later in the rotation. At either end it does nothing.</summary>
    public async Task<ProviderChange> MoveAsync(string? name, bool up, string caller, CancellationToken ct = default)
    {
        var order = (await store.ListAsync(ct)).Select(p => p.Name).ToList();
        var index = order.FindIndex(n => string.Equals(n, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return ProviderChange.Missing();
        }

        var target = up ? index - 1 : index + 1;
        if (target < 0 || target >= order.Count)
        {
            return ProviderChange.Ok();
        }

        (order[index], order[target]) = (order[target], order[index]);
        await store.SetOrderAsync(order, ct);
        await roster.RefreshAsync(ct);
        await Record("provider.moved", order[target], caller, ct);
        return ProviderChange.Ok();
    }

    public async Task<ProviderChange> RemoveAsync(string? name, bool confirmed, string caller, CancellationToken ct = default)
    {
        var stored = await FindAsync(name, ct);
        if (stored is null)
        {
            return ProviderChange.Missing();
        }

        if (!confirmed)
        {
            return ProviderChange.Refused("Confirm", $"Tick the box to confirm that {stored.Name} should be removed.");
        }

        await store.RemoveAsync(stored.Name, ct);
        await roster.RefreshAsync(ct);
        await Record("provider.removed", stored.Name, caller, ct);
        return ProviderChange.Ok();
    }

    private sealed record CheckedForm(
        Dictionary<string, string> Errors,
        QuotaPolicy? Quota,
        IReadOnlyDictionary<string, string> Values,
        string? WebhookSecret,
        IReadOnlyList<string> Domains);

    /// <summary>
    /// Checks every field (PRV-006). On an edit (<paramref name="stored"/> given) an empty secret keeps the stored value (PRV-007), unless the
    /// stored values cannot be read, in which case every required value must be typed again (PRV-014).
    /// </summary>
    private static CheckedForm Check(IProviderAdapter adapter, ProviderForm form, StoredProvider? stored)
    {
        var errors = new Dictionary<string, string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var kept = stored is { Readable: true, Values: not null } ? stored.Values : null;

        foreach (var field in adapter.Fields)
        {
            var typed = form.Values.GetValueOrDefault(field.Key);
            var value = field.Secret ? typed ?? string.Empty : (typed ?? string.Empty).Trim();

            if (value.Length == 0 && field.Secret && kept is not null && kept.TryGetValue(field.Key, out var existing))
            {
                values[field.Key] = existing;
                continue;
            }

            if (value.Trim().Length == 0)
            {
                // PRV-020: an optional field left empty (with nothing stored to keep) is simply not stored.
                if (!field.Optional)
                {
                    errors[field.Key] = "Required.";
                }
            }
            else if (value.Length > MaxValueLength)
            {
                errors[field.Key] = $"At most {MaxValueLength} characters.";
            }
            else if (value.Any(char.IsControl))
            {
                errors[field.Key] = "Must not contain control characters or line breaks.";
            }
            else if (field.Choices is { Count: > 0 } choices)
            {
                var choice = choices.FirstOrDefault(c => string.Equals(c, value, StringComparison.OrdinalIgnoreCase));
                if (choice is null)
                {
                    errors[field.Key] = "Must be one of: " + string.Join(", ", choices) + ".";
                }
                else
                {
                    values[field.Key] = choice;
                }
            }
            else
            {
                values[field.Key] = field.Secret ? value.Trim() : value;
            }
        }

        // An empty limit means no limit: the provider is used until it says its own limit is reached (ROT-014).
        QuotaPolicy? quota = null;
        var limitText = (form.Limit ?? string.Empty).Trim();
        int? limit = null;
        if (limitText.Length > 0)
        {
            if (int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= MaxLimit)
            {
                limit = parsed;
            }
            else
            {
                errors["Limit"] = $"Leave it empty for no limit, or enter a whole number from 1 to {MaxLimit:N0}.";
            }
        }

        if (!Enum.TryParse<QuotaWindow>((form.Window ?? string.Empty).Trim(), ignoreCase: true, out var window)
            || !Enum.IsDefined(window)
            || int.TryParse(form.Window, out _))
        {
            errors["Window"] = "Choose Hourly, Daily or Monthly.";
        }
        else if (!errors.ContainsKey("Limit"))
        {
            quota = new QuotaPolicy(limit, window);
        }

        string? webhookSecret = null;
        if (adapter.HasWebhooks)
        {
            var typedSecret = (form.WebhookSecret ?? string.Empty).Trim();
            if (form.RemoveWebhookSecret)
            {
                webhookSecret = null;
            }
            else if (typedSecret.Length == 0)
            {
                webhookSecret = stored is { Readable: true } ? stored.WebhookSecret : null;
            }
            else if (typedSecret.Length > MaxValueLength || typedSecret.Any(char.IsControl))
            {
                errors["WebhookSecret"] = $"At most {MaxValueLength} characters, with no control characters or line breaks.";
            }
            else
            {
                webhookSecret = typedSecret;
            }
        }

        // PRV-017: sending domains, not secret; empty means the provider sends for no domain.
        var domains = SendingDomains.Parse(form.Domains);
        if (domains.Error is not null)
        {
            errors["Domains"] = domains.Error;
        }

        // The adapter has the last word on its own values (PRV-006). Its message is meant for the owner and never contains the value.
        if (errors.Count == 0)
        {
            try
            {
                adapter.CreateSender(values);
            }
            catch (ArgumentException ex)
            {
                errors["Credentials"] = Readable(ex);
            }

            if (webhookSecret is not null)
            {
                try
                {
                    adapter.CreateReceiver(webhookSecret);
                }
                catch (ArgumentException ex)
                {
                    errors["WebhookSecret"] = Readable(ex);
                }
            }
        }

        return new CheckedForm(errors, quota, values, webhookSecret, domains.Domains);
    }

    /// <summary>The exception's message without the " (Parameter 'x')" that .NET appends.</summary>
    private static string Readable(ArgumentException ex)
    {
        var message = ex.Message;
        var cut = message.IndexOf(" (Parameter '", StringComparison.Ordinal);
        return cut > 0 ? message[..cut] : message;
    }

    /// <summary>True when a secret field was typed, or a non-secret field differs from what is stored.</summary>
    private static bool CredentialTyped(IProviderAdapter adapter, ProviderForm form, StoredProvider stored) =>
        adapter.Fields.Any(f =>
        {
            var typed = form.Values.GetValueOrDefault(f.Key);
            return f.Secret
                ? !string.IsNullOrWhiteSpace(typed)
                : !string.Equals((typed ?? string.Empty).Trim(), stored.Values?.GetValueOrDefault(f.Key) ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });

    /// <summary>The adapter's key check; a check that breaks its promise not to throw counts as unreachable. Cancellation propagates.</summary>
    private static async Task<KeyCheck> CheckKeysAsync(IProviderAdapter adapter, IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        try
        {
            return await adapter.CheckKeysAsync(values, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A failing check must not stop the owner from saving; its message may hold a value, so it is not shown.
        catch (Exception)
#pragma warning restore CA1031
        {
            return KeyCheck.Unreachable("The check failed unexpectedly.");
        }
    }

    private Task Record(string action, string target, string caller, CancellationToken ct) =>
        audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), action, target, caller), ct);
}
