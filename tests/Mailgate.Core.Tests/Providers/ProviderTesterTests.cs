using Mailgate.Core.Alerts;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Suppression;

namespace Mailgate.Core.Tests.Providers;

/// <summary>PRV-022 to PRV-026: a test send straight through one provider.</summary>
public class ProviderTesterTests
{
    private const string Caller = "10.0.0.5";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly InMemoryProviderStore _store = new();
    private readonly FakeProviderAdapter _alpha = new("alpha");
    private readonly FakeProviderAdapter _beta = new("beta");
    private readonly InMemorySiteStore _sites = new();
    private readonly InMemorySuppressionList _suppressions = new();
    private readonly InMemoryWorkQueue _messages = new();
    private readonly RecordingSelector _selector = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly RecordingAlerts _alerts = new();
    private readonly FakeTime _time = new(Now);

    private async Task<ProviderTester> TesterAsync(IReadOnlyList<string>? alphaDomains = null)
    {
        // ROT-015: a provider sends only for the domains it lists.
        await _store.AddAsync(new ProviderSettings("alpha", new QuotaPolicy(100, QuotaWindow.Daily), new Dictionary<string, string> { ["ApiKey"] = "k", ["Region"] = "US" }, null, alphaDomains ?? ["shop.example", "blog.example"]));
        await _store.AddAsync(new ProviderSettings("beta", new QuotaPolicy(100, QuotaWindow.Daily), new Dictionary<string, string> { ["ApiKey"] = "k", ["Region"] = "US" }, null, ["shop.example", "blog.example"]));
        var roster = new ProviderRoster(_store, [_alpha, _beta], _alerts);
        await roster.RefreshAsync();
        _sites.Put(Site("shop", "Shop", "hello@shop.example"));
        _sites.Put(Site("blog", "Blog", "news@blog.example"));
        _sites.Put(Site("bare", "Bare", null));
        _sites.Put(Site("off", "Off", "off@shop.example"));
        _sites.Disable("off");
        return new ProviderTester(roster, [_alpha, _beta], _sites, _suppressions, _messages, _selector, _audit, _time);
    }

    private static SiteRecord Site(string id, string name, string? from) =>
        new(id, name, null, new string('a', 64), 10, [], true, Now, Now, from);

    private static ProviderTestForm Form(string? site = "shop", string? to = "owner@example.org") => new(site, to);

    [Fact]
    public async Task Offers_only_enabled_sites_with_a_From_address_the_provider_may_send_for()
    {
        var tester = await TesterAsync(alphaDomains: ["shop.example"]);

        var page = await tester.PageAsync("alpha");

        Assert.NotNull(page);
        Assert.Equal("Fake alpha", page.DisplayName);
        Assert.Equal(["shop"], page.Sites.Select(s => s.Id));
        Assert.Equal(["blog", "shop"], (await tester.PageAsync("beta"))!.Sites.Select(s => s.Id).Order());
    }

    [Fact]
    public async Task A_provider_without_sending_domains_offers_no_site()
    {
        var tester = await TesterAsync(alphaDomains: []);

        Assert.Empty((await tester.PageAsync("alpha"))!.Sites);
    }

    [Fact]
    public async Task A_provider_that_is_not_in_rotation_is_not_found()
    {
        var tester = await TesterAsync();

        Assert.Null(await tester.PageAsync("gamma"));
        Assert.Null(await tester.PageAsync(null));
        var result = await tester.SendAsync("gamma", Form(), Caller);
        Assert.True(result.NotFound);
        Assert.Empty(_messages.Messages);
    }

    [Fact]
    public async Task Sends_one_fixed_message_through_that_provider_from_the_sites_own_address()
    {
        var tester = await TesterAsync();
        _beta.Sender.Enqueue(SendResult.Sent("<abc@provider>"));

        var result = await tester.SendAsync("BETA", Form(), Caller);

        Assert.True(result.Succeeded);
        var email = Assert.Single(_beta.Sender.Received);
        Assert.Empty(_alpha.Sender.Received);
        Assert.Equal("owner@example.org", email.To);
        Assert.Equal("hello@shop.example", email.FromAddress);
        Assert.Equal("Shop", email.FromName);
        Assert.Equal("mailgate test through Fake beta", email.Subject);
        Assert.Null(email.HtmlBody);
        Assert.Contains("Fake beta", email.TextBody);
        Assert.Contains("shop", email.TextBody);
        Assert.Contains("2026-12-18 10:00", email.TextBody);
        Assert.Equal(["beta"], _selector.Sent);
    }

    [Fact]
    public async Task An_accepted_test_is_stored_as_a_sent_test_message_of_its_site()
    {
        var tester = await TesterAsync();
        _alpha.Sender.Enqueue(SendResult.Sent("<abc@provider>"));

        var result = await tester.SendAsync("alpha", Form(), Caller);

        var message = Assert.Single(_messages.Messages);
        Assert.Equal(result.MessageId, message.Id);
        Assert.True(message.IsTest);
        Assert.Equal("shop", message.SiteId);
        Assert.Equal(MessageStatus.Sent, message.Status);
        Assert.Equal("alpha", message.Provider);
        Assert.Equal("abc@provider", message.ProviderMessageId);
        Assert.Equal(Now, message.SentAt);
        Assert.Equal(Now, message.FinishedAt);
        Assert.Equal("abc@provider", result.Send!.ProviderMessageId);
    }

    [Fact]
    public async Task A_refused_test_is_stored_as_a_failed_test_message_with_the_provider_and_its_answer()
    {
        var tester = await TesterAsync();
        _alpha.Sender.Enqueue(SendResult.PermanentFailure("Fake: sender not verified"));

        var result = await tester.SendAsync("alpha", Form(), Caller);

        Assert.NotNull(result.MessageId);
        var message = Assert.Single(_messages.Messages);
        Assert.True(message.IsTest);
        Assert.Equal(MessageStatus.Failed, message.Status);
        Assert.Equal("alpha", message.Provider);
        Assert.Equal("Fake: sender not verified", message.LastError);
        Assert.Equal(1, message.Attempts);
        Assert.Equal(Now, message.FinishedAt);
        Assert.Equal(SendOutcome.PermanentFailure, result.Send!.Outcome);
        Assert.Empty(_selector.Sent);
    }

    [Fact]
    public async Task An_adapter_that_throws_is_a_temporary_failure_not_a_crash()
    {
        var store = new InMemoryProviderStore();
        await store.AddAsync(new ProviderSettings("boom", new QuotaPolicy(1, QuotaWindow.Daily), new Dictionary<string, string> { ["ApiKey"] = "k", ["Region"] = "US" }, null, ["shop.example"]));
        var adapter = new FakeProviderAdapter("boom", sender: new ScriptedProvider("boom") { ThrowInstead = new HttpRequestException("down") });
        var roster = new ProviderRoster(store, [adapter]);
        await roster.RefreshAsync();
        _sites.Put(Site("shop", "Shop", "hello@shop.example"));
        var tester = new ProviderTester(roster, [adapter], _sites, _suppressions, _messages, _selector, _audit, _time);

        var result = await tester.SendAsync("boom", Form(), Caller);

        Assert.Equal(SendOutcome.TransientFailure, result.Send!.Outcome);
        Assert.Contains("down", Assert.Single(_messages.Messages).LastError);
    }

    [Fact]
    public async Task A_quota_answer_is_reported_to_rotation_and_no_alert_is_raised()
    {
        var tester = await TesterAsync();
        _alpha.Sender.Enqueue(SendResult.QuotaExceeded("Fake: limit reached"));
        _beta.Sender.Enqueue(SendResult.TransientFailure("Fake: key refused") with { NeedsOwner = true });

        await tester.SendAsync("alpha", Form(), Caller);
        await tester.SendAsync("beta", Form(), Caller);

        Assert.Equal(["alpha"], _selector.QuotaExceeded);
        Assert.Empty(_alerts.Raised);
    }

    [Theory]
    [InlineData("blog", "owner@example.org", "SiteId")]
    [InlineData("bare", "owner@example.org", "SiteId")]
    [InlineData("off", "owner@example.org", "SiteId")]
    [InlineData("nope", "owner@example.org", "SiteId")]
    [InlineData(null, "owner@example.org", "SiteId")]
    [InlineData("shop", "not an address", "Recipient")]
    [InlineData("shop", "Owner <owner@example.org>", "Recipient")]
    [InlineData("shop", null, "Recipient")]
    public async Task A_site_that_is_not_offered_or_an_invalid_recipient_is_refused_and_nothing_is_sent(string? site, string? to, string field)
    {
        var tester = await TesterAsync(alphaDomains: ["shop.example"]);

        var result = await tester.SendAsync("alpha", Form(site, to), Caller);

        Assert.False(result.Succeeded);
        Assert.True(result.Errors.ContainsKey(field));
        Assert.Empty(_alpha.Sender.Received);
        Assert.Empty(_messages.Messages);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task A_suppressed_recipient_is_refused_and_nothing_is_sent()
    {
        var tester = await TesterAsync();
        await _suppressions.AddAsync("owner@example.org", SuppressionReason.HardBounce, "brevo", Now);

        var result = await tester.SendAsync("alpha", Form(to: "OWNER@example.org"), Caller);

        Assert.Contains("suppression", result.Errors["Recipient"]);
        Assert.Empty(_alpha.Sender.Received);
        Assert.Empty(_messages.Messages);
    }

    [Fact]
    public async Task Only_one_test_per_provider_per_minute()
    {
        var tester = await TesterAsync();

        Assert.True((await tester.SendAsync("alpha", Form(), Caller)).Succeeded);
        var again = await tester.SendAsync("alpha", Form(), Caller);
        Assert.True((await tester.SendAsync("beta", Form(), Caller)).Succeeded);

        Assert.False(again.Succeeded);
        Assert.Contains("minute", again.Errors["Provider"]);
        Assert.Single(_alpha.Sender.Received);

        _time.Set(Now.AddMinutes(1));
        Assert.True((await tester.SendAsync("alpha", Form(), Caller)).Succeeded);
    }

    [Fact]
    public async Task Every_test_sent_is_audited_with_provider_and_site_but_never_the_recipient()
    {
        var tester = await TesterAsync();
        _beta.Sender.Enqueue(SendResult.PermanentFailure("Fake: no"));

        await tester.SendAsync("alpha", Form(), Caller);
        await tester.SendAsync("beta", Form(site: "blog"), Caller);

        Assert.Collection(
            _audit.Entries.OrderBy(e => e.Target),
            e => Assert.Equal(("provider.test", "alpha: shop", Caller), (e.Action, e.Target, e.Address)),
            e => Assert.Equal(("provider.test", "beta: blog", Caller), (e.Action, e.Target, e.Address)));
        Assert.DoesNotContain(_audit.Entries, e => (e.Target ?? string.Empty).Contains("owner", StringComparison.Ordinal));
    }

    private sealed class RecordingSelector : IProviderSelector
    {
        public List<string> Sent { get; } = [];

        public List<string> QuotaExceeded { get; } = [];

        public Task<ProviderChoice> SelectAsync(CancellationToken ct = default) => throw new NotSupportedException("A test never uses rotation's choice.");

        public Task RecordSentAsync(string provider, CancellationToken ct = default)
        {
            Sent.Add(provider);
            return Task.CompletedTask;
        }

        public Task ReportQuotaExceededAsync(string provider, CancellationToken ct = default)
        {
            QuotaExceeded.Add(provider);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAlerts : IAlertSink
    {
        public List<Alert> Raised { get; } = [];

        public bool Enabled => true;

        public void Raise(Alert alert) => Raised.Add(alert);
    }
}
