namespace Mailgate.Core.Sites;

/// <summary>
/// The sites requests are checked against: a snapshot of the store, replaced as a whole by <see cref="RefreshAsync"/>. A refresh that
/// fails (a stored site breaks a rule) leaves the previous snapshot in place. Call it at start and after every change to the store.
/// </summary>
public sealed class SiteDirectory(ISiteStore store)
{
    private volatile ApiKeyAuthenticator? _current;

    /// <summary>How many sites are loaded, enabled or not.</summary>
    public int Count => Current.Count;

    private ApiKeyAuthenticator Current =>
        _current ?? throw new InvalidOperationException("The sites have not been loaded yet. Call RefreshAsync at start-up.");

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var records = await store.ListAsync(ct);
        _current = new ApiKeyAuthenticator(records.Select(r => r.ToSite()).ToList());
    }

    public Site? Authenticate(string? key) => Current.Authenticate(key);
}
