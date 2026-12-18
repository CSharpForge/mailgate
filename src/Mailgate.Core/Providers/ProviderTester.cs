using System.Globalization;
using Mailgate.Core.Admin;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Core.Suppression;

namespace Mailgate.Core.Providers;

/// <summary>What the owner typed into the test form. Both values are raw text.</summary>
public sealed record ProviderTestForm(string? SiteId, string? Recipient);

/// <summary>The test form for one provider: its display name and the sites it may send a test for (PRV-022).</summary>
public sealed record ProviderTestPage(string Provider, string DisplayName, IReadOnlyList<SiteRecord> Sites);

/// <summary>
/// The outcome of a test. <see cref="Errors"/> names each field that was refused (nothing was sent then); otherwise the test was sent,
/// <see cref="MessageId"/> is the stored test message and <see cref="Send"/> is what the provider answered.
/// </summary>
public sealed record ProviderTestResult(IReadOnlyDictionary<string, string> Errors, Guid? MessageId = null, SendResult? Send = null, bool NotFound = false)
{
    private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();

    /// <summary>A test was sent, whatever the provider answered.</summary>
    public bool Succeeded => MessageId is not null;

    public static ProviderTestResult Missing() => new(NoErrors, NotFound: true);

    public static ProviderTestResult Refused(string field, string message) => new(new Dictionary<string, string> { [field] = message });

    public static ProviderTestResult Sent(Guid messageId, SendResult send) => new(NoErrors, messageId, send);
}

/// <summary>
/// Sends one fixed test message straight through one provider's adapter, outside rotation's order (provider-setup.md PRV-022 to PRV-026).
/// The test is counted like any send, stored as a finished test message so the provider's delivery report attaches to it, audited,
/// and limited to one per provider per minute. It raises no alert: the owner is looking at the answer.
/// </summary>
public sealed class ProviderTester
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    private readonly ProviderRoster _roster;
    private readonly IReadOnlyList<IProviderAdapter> _adapters;
    private readonly ISiteStore _sites;
    private readonly ISuppressionList _suppression;
    private readonly IMessageEnqueuer _messages;
    private readonly IProviderSelector _selector;
    private readonly IAuditLog _audit;
    private readonly TimeProvider _time;
    private readonly AttemptLimiter _limiter;

    public ProviderTester(
        ProviderRoster roster,
        IEnumerable<IProviderAdapter> adapters,
        ISiteStore sites,
        ISuppressionList suppression,
        IMessageEnqueuer messages,
        IProviderSelector selector,
        IAuditLog audit,
        TimeProvider time)
    {
        _roster = roster;
        _adapters = adapters.ToList();
        _sites = sites;
        _suppression = suppression;
        _messages = messages;
        _selector = selector;
        _audit = audit;
        _time = time;
        _limiter = new AttemptLimiter(1, MinInterval, time);
    }

    /// <summary>The form for a provider in rotation; null for any other name (PRV-022).</summary>
    public async Task<ProviderTestPage?> PageAsync(string? provider, CancellationToken ct = default)
    {
        var name = InRotation(provider);
        if (name is null)
        {
            return null;
        }

        var domains = _roster.Current.Domains.GetValueOrDefault(name);
        var sites = (await _sites.ListAsync(ct))
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.FromAddress) && SendingDomains.Allows(domains, s.FromAddress))
            .OrderBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
        return new ProviderTestPage(name, DisplayName(name), sites);
    }

    public async Task<ProviderTestResult> SendAsync(string? provider, ProviderTestForm form, string caller, CancellationToken ct = default)
    {
        var page = await PageAsync(provider, ct);
        var sender = page is null ? null : _roster.Find(page.Provider);
        if (page is null || sender is null)
        {
            return ProviderTestResult.Missing();
        }

        var site = page.Sites.FirstOrDefault(s => string.Equals(s.Id, form.SiteId?.Trim(), StringComparison.Ordinal));
        if (site is null)
        {
            return ProviderTestResult.Refused(nameof(form.SiteId), "Choose a site from the list: an enabled site with a From address this provider may send for.");
        }

        var recipient = form.Recipient?.Trim();
        if (!EmailAddressRules.IsPlainAddress(recipient))
        {
            return ProviderTestResult.Refused(nameof(form.Recipient), "Enter one email address, with no name, spaces or line breaks.");
        }

        if (await _suppression.FindAsync(recipient!, ct) is { } listed)
        {
            return ProviderTestResult.Refused(nameof(form.Recipient), $"This address is on the suppression list ({listed.Reason}). Remove it there first, or use another address.");
        }

        if (_limiter.IsBlocked(page.Provider))
        {
            return ProviderTestResult.Refused("Provider", $"{page.DisplayName} was tested less than a minute ago. Wait a minute and try again.");
        }

        _limiter.RecordFailure(page.Provider);
        var now = _time.GetUtcNow();
        var email = new OutgoingEmail(recipient!, site.DisplayName, null, "mailgate test through " + page.DisplayName, null, Body(page.DisplayName, site.Id, now), site.FromAddress);

        var result = await SendThroughAsync(sender, email, ct);
        if (result.Outcome == SendOutcome.Sent)
        {
            await _selector.RecordSentAsync(page.Provider, ct);
        }
        else if (result.Outcome == SendOutcome.QuotaExceeded)
        {
            await _selector.ReportQuotaExceededAsync(page.Provider, ct);
        }

        var message = QueuedMessage.CreateTest(site.Id, email, page.Provider, result, now);
        await _messages.EnqueueAsync(message, ct);
        await _audit.AppendAsync(AuditEntry.Create(now, "provider.test", $"{page.Provider}: {site.Id}", caller), ct);
        return ProviderTestResult.Sent(message.Id, result);
    }

    private static string Body(string provider, string site, DateTimeOffset at) =>
        string.Create(CultureInfo.InvariantCulture, $"""
            This is a test sent from the mailgate admin interface through {provider} for the site "{site}", at {at.UtcDateTime:yyyy-MM-dd HH:mm} UTC.

            If you can read this, {provider} sends for this site's From address.
            """);

    private static async Task<SendResult> SendThroughAsync(IEmailProvider provider, OutgoingEmail email, CancellationToken ct)
    {
        try
        {
            return await provider.SendAsync(email, ct);
        }
        // As in the dispatcher: only a cancellation the caller asked for propagates, and the text never carries the message.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return SendResult.TransientFailure($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private string? InRotation(string? provider) =>
        _roster.Current.Rotation.FirstOrDefault(p => string.Equals(p.Name, provider?.Trim(), StringComparison.OrdinalIgnoreCase))?.Name;

    private string DisplayName(string name) =>
        _adapters.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? name;
}
