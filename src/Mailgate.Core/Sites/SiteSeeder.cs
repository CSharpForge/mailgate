namespace Mailgate.Core.Sites;

public enum SiteSeedOutcome
{
    /// <summary>No sites were configured, so there was nothing to import.</summary>
    NothingConfigured,

    /// <summary>The store was empty and the configured sites were stored.</summary>
    Imported,

    /// <summary>Sites were configured but the store already holds sites, so the configuration was left alone.</summary>
    IgnoredStoreHasSites,
}

public sealed record SiteSeedResult(SiteSeedOutcome Outcome, int Imported);

/// <summary>
/// Moves the sites written in the configuration file into an empty store once, keeping their key hashes so no site needs a new key.
/// After that the store is the only source and the configured sites are ignored.
/// </summary>
public static class SiteSeeder
{
    /// <summary>
    /// A configured site that breaks a rule stops the import, naming the site, and nothing is stored. Configured sites are not checked
    /// at all when they are going to be ignored.
    /// </summary>
    public static async Task<SiteSeedResult> SeedAsync(ISiteStore store, IReadOnlyList<SiteRecord> configured, CancellationToken ct = default)
    {
        if (configured.Count == 0)
        {
            return new SiteSeedResult(SiteSeedOutcome.NothingConfigured, 0);
        }

        if ((await store.ListAsync(ct)).Count > 0)
        {
            return new SiteSeedResult(SiteSeedOutcome.IgnoredStoreHasSites, 0);
        }

        // Builds the authenticator only to check ids, key hashes, rate limits, field lengths and networks.
        _ = new ApiKeyAuthenticator(configured.Select(s => s.ToSite()).ToList());

        var imported = await store.ImportIfEmptyAsync(configured, ct);
        return imported > 0
            ? new SiteSeedResult(SiteSeedOutcome.Imported, imported)
            : new SiteSeedResult(SiteSeedOutcome.IgnoredStoreHasSites, 0);
    }
}
