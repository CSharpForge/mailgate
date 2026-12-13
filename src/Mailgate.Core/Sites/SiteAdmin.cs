using Mailgate.Core.Admin;

namespace Mailgate.Core.Sites;

/// <summary>
/// The outcome of a change to a site. When a key was made (a new site, a rotation) it is in <see cref="Key"/>: it is shown to the owner
/// once and is not kept anywhere. Errors hold one message per field that was not acceptable; nothing was changed then.
/// </summary>
public sealed record SiteChange(bool Succeeded, IReadOnlyDictionary<string, string> Errors, string? Key = null, bool NotFound = false)
{
    private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();

    public static SiteChange Ok(string? key = null) => new(true, NoErrors, key);

    public static SiteChange Refused(IReadOnlyDictionary<string, string> errors) => new(false, errors);

    public static SiteChange Missing() => new(false, NoErrors, NotFound: true);
}

/// <summary>
/// Create, edit, re-key and disable sites for the admin interface. Every change is checked first and then takes effect for the next
/// request (the directory is reloaded) and is recorded in the audit log with the site id and the caller's address, never a key or hash.
/// </summary>
public sealed class SiteAdmin(ISiteStore store, SiteDirectory directory, IAuditLog audit, TimeProvider time)
{
    public async Task<SiteChange> CreateAsync(SiteForm form, string address, CancellationToken ct = default)
    {
        var existing = await store.ListAsync(ct);
        var checkedForm = SiteFormValidator.Validate(form, creating: true, existing.Select(s => s.Id));
        if (checkedForm.Errors.Count > 0)
        {
            return SiteChange.Refused(checkedForm.Errors);
        }

        var key = SiteKeys.Generate();
        var now = time.GetUtcNow();
        var added = await store.AddAsync(
            new SiteRecord(
                checkedForm.Id, checkedForm.DisplayName, checkedForm.ReplyTo, ApiKeyAuthenticator.Hash(key), checkedForm.RatePerMinute,
                checkedForm.AllowedNetworks, Enabled: true, now, now, checkedForm.FromAddress),
            ct);
        if (added != SiteAddResult.Added)
        {
            return SiteChange.Refused(new Dictionary<string, string>
            {
                ["Id"] = added == SiteAddResult.IdTaken
                    ? "That id is already used by a site (ids are never reused, even by a disabled site)."
                    : "A key clash happened by chance. Try again.",
            });
        }

        await directory.RefreshAsync(ct);
        await Record("site.created", checkedForm.Id, address, ct);
        return SiteChange.Ok(key);
    }

    public async Task<SiteChange> UpdateAsync(string id, SiteForm form, string address, CancellationToken ct = default)
    {
        var site = await FindAsync(id, ct);
        if (site is null)
        {
            return SiteChange.Missing();
        }

        var checkedForm = SiteFormValidator.Validate(form, creating: false, []);
        if (checkedForm.Errors.Count > 0)
        {
            return SiteChange.Refused(checkedForm.Errors);
        }

        await store.UpdateAsync(
            site.Id, checkedForm.DisplayName, checkedForm.ReplyTo, checkedForm.RatePerMinute, checkedForm.AllowedNetworks, checkedForm.FromAddress, ct);
        await directory.RefreshAsync(ct);
        await Record("site.updated", site.Id, address, ct);
        return SiteChange.Ok();
    }

    /// <summary>Makes a new key; the old one stops working at once.</summary>
    public async Task<SiteChange> RotateKeyAsync(string id, string address, CancellationToken ct = default)
    {
        var site = await FindAsync(id, ct);
        if (site is null)
        {
            return SiteChange.Missing();
        }

        var key = SiteKeys.Generate();
        await store.SetKeyHashAsync(site.Id, ApiKeyAuthenticator.Hash(key), time.GetUtcNow(), ct);
        await directory.RefreshAsync(ct);
        await Record("site.key_rotated", site.Id, address, ct);
        return SiteChange.Ok(key);
    }

    public async Task<SiteChange> SetEnabledAsync(string id, bool enabled, string address, CancellationToken ct = default)
    {
        var site = await FindAsync(id, ct);
        if (site is null)
        {
            return SiteChange.Missing();
        }

        if (site.Enabled != enabled)
        {
            await store.SetEnabledAsync(site.Id, enabled, ct);
            await directory.RefreshAsync(ct);
            await Record(enabled ? "site.enabled" : "site.disabled", site.Id, address, ct);
        }

        return SiteChange.Ok();
    }

    private async Task<SiteRecord?> FindAsync(string id, CancellationToken ct) =>
        (await store.ListAsync(ct)).FirstOrDefault(s => string.Equals(s.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    private Task Record(string action, string siteId, string address, CancellationToken ct) =>
        audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), action, siteId, address), ct);
}
