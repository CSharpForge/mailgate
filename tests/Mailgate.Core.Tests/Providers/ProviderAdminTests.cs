using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;

namespace Mailgate.Core.Tests.Providers;

/// <summary>PRV-005 to PRV-010, PRV-015 and PRV-020: the rules behind the Providers page.</summary>
public class ProviderAdminTests
{
    private const string Caller = "10.0.0.5";

    private readonly InMemoryProviderStore _store = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly FakeProviderAdapter _alpha = new("alpha");
    private readonly FakeProviderAdapter _beta = new("beta", hasWebhooks: false);
    private readonly ProviderRoster _roster;
    private readonly ProviderAdmin _admin;

    public ProviderAdminTests()
    {
        _roster = new ProviderRoster(_store, [_alpha, _beta]);
        _admin = new ProviderAdmin(_store, _roster, [_alpha, _beta], _audit, new FakeTime(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)));
    }

    private static ProviderForm Form(string? apiKey = "key-1", string? region = "us", string? limit = "300", string? window = "Daily", string? webhookSecret = null, bool removeSecret = false) =>
        new(new Dictionary<string, string?> { ["ApiKey"] = apiKey, ["Region"] = region }, limit, window, webhookSecret, removeSecret);

    [Fact]
    public async Task Adding_a_provider_needs_no_shared_from_address()
    {
        var result = await _admin.AddAsync("alpha", Form(), Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(["alpha"], _roster.Current.Rotation.Select(p => p.Name));
    }

    [Fact]
    public async Task Adding_a_provider_stores_it_last_rebuilds_rotation_and_audits_without_secrets()
    {
        await _admin.AddAsync("beta", Form(limit: "10"), Caller);

        var result = await _admin.AddAsync("ALPHA", Form(apiKey: " key-1 ", webhookSecret: "hook-secret"), Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(["beta", "alpha"], _store.Providers.Select(p => p.Name));
        var alpha = _store.Providers[1];
        Assert.Equal(new QuotaPolicy(300, QuotaWindow.Daily), alpha.Quota);
        Assert.Equal("key-1", alpha.Values["ApiKey"]);
        Assert.Equal("US", alpha.Values["Region"]);
        Assert.Equal("hook-secret", alpha.WebhookSecret);
        Assert.Equal(["beta", "alpha"], _roster.Current.Rotation.Select(p => p.Name));
        Assert.NotNull(_roster.FindReceiver("alpha"));
        var entry = _audit.Entries.Last();
        Assert.Equal(("provider.added", "alpha", Caller), (entry.Action, entry.Target, entry.Address));
        Assert.DoesNotContain(_audit.Entries, e => (e.Target ?? "").Contains("key-1") || (e.Target ?? "").Contains("hook-secret"));
    }

    [Fact]
    public async Task Only_types_with_an_adapter_that_are_not_added_yet_can_be_added()
    {
        await _admin.AddAsync("alpha", Form(), Caller);

        Assert.Equal(["beta"], (await _admin.AvailableAsync()).Select(a => a.Name));
        Assert.True((await _admin.AddAsync("alpha", Form(), Caller)).Errors.ContainsKey("Type"));
        Assert.True((await _admin.AddAsync("nope", Form(), Caller)).Errors.ContainsKey("Type"));
        Assert.Single(_store.Providers);
    }

    public static TheoryData<ProviderForm, string> BadForms() => new()
    {
        { Form(apiKey: ""), "ApiKey" },
        { Form(apiKey: "   "), "ApiKey" },
        { Form(apiKey: new string('k', 1001)), "ApiKey" },
        { Form(apiKey: "line\nbreak"), "ApiKey" },
        { Form(region: "AU"), "Region" },
        { Form(region: null), "Region" },
        { Form(limit: "0"), "Limit" },
        { Form(limit: "10000001"), "Limit" },
        { Form(limit: "-5"), "Limit" },
        { Form(limit: "1.5"), "Limit" },
        { Form(window: "Weekly"), "Window" },
        { Form(window: "0"), "Window" },
        { Form(window: ""), "Window" },
        { Form(apiKey: FakeProviderAdapter.Refused), "Credentials" },
        { Form(webhookSecret: FakeProviderAdapter.Refused), "WebhookSecret" },
        { Form(webhookSecret: "a\u0001b"), "WebhookSecret" },
    };

    [Theory]
    [MemberData(nameof(BadForms))]
    public async Task A_bad_field_is_refused_by_name_and_changes_nothing(ProviderForm form, string field)
    {
        var audited = _audit.Entries.Count;

        var result = await _admin.AddAsync("alpha", form, Caller);

        Assert.False(result.Succeeded);
        Assert.True(result.Errors.ContainsKey(field), string.Join(", ", result.Errors.Keys));
        Assert.Empty(_store.Providers);
        Assert.Equal(audited, _audit.Entries.Count);
    }

    [Fact]
    public async Task A_provider_without_webhooks_never_stores_a_webhook_secret()
    {

        await _admin.AddAsync("beta", Form(webhookSecret: "whatever"), Caller);

        Assert.Null(_store.Providers.Single().WebhookSecret);
    }

    [Fact]
    public async Task Editing_with_empty_secrets_keeps_them_and_changes_the_rest()
    {
        await _admin.AddAsync("alpha", Form(webhookSecret: "hook-secret"), Caller);

        var result = await _admin.UpdateAsync("alpha", Form(apiKey: "", region: "EU", limit: "50", window: "Monthly", webhookSecret: ""), Caller);

        Assert.True(result.Succeeded);
        var alpha = _store.Providers.Single();
        Assert.Equal("key-1", alpha.Values["ApiKey"]);
        Assert.Equal("EU", alpha.Values["Region"]);
        Assert.Equal(new QuotaPolicy(50, QuotaWindow.Monthly), alpha.Quota);
        Assert.Equal("hook-secret", alpha.WebhookSecret);
        Assert.Equal(new QuotaPolicy(50, QuotaWindow.Monthly), _roster.Current.Rotation.Single().Quota);
        Assert.Equal("provider.updated", _audit.Entries.Last().Action);
    }

    [Fact]
    public async Task Editing_can_replace_or_remove_the_secrets()
    {
        await _admin.AddAsync("alpha", Form(webhookSecret: "hook-secret"), Caller);

        await _admin.UpdateAsync("alpha", Form(apiKey: "key-2", webhookSecret: "hook-2"), Caller);
        Assert.Equal(("key-2", "hook-2"), (_store.Providers.Single().Values["ApiKey"], _store.Providers.Single().WebhookSecret));

        await _admin.UpdateAsync("alpha", Form(apiKey: "", removeSecret: true), Caller);
        Assert.Null(_store.Providers.Single().WebhookSecret);
        Assert.Null(_roster.FindReceiver("alpha"));
    }

    [Fact]
    public async Task A_provider_whose_secrets_cannot_be_read_needs_them_typed_again_and_is_repaired_by_that()
    {
        await _admin.AddAsync("alpha", Form(), Caller);
        _store.Unreadable.Add("alpha");
        await _roster.RefreshAsync();

        var refused = await _admin.UpdateAsync("alpha", Form(apiKey: ""), Caller);
        Assert.True(refused.Errors.ContainsKey("ApiKey"));

        var repaired = await _admin.UpdateAsync("alpha", Form(apiKey: "key-3"), Caller);
        Assert.True(repaired.Succeeded);
        Assert.Equal(["alpha"], _roster.Current.Rotation.Select(p => p.Name));
    }

    [Fact]
    public async Task Editing_or_removing_an_unknown_provider_is_not_found()
    {

        Assert.True((await _admin.UpdateAsync("nope", Form(), Caller)).NotFound);
        Assert.True((await _admin.RemoveAsync("nope", confirmed: true, Caller)).NotFound);
        Assert.True((await _admin.MoveAsync("nope", up: true, Caller)).NotFound);
    }

    [Fact]
    public async Task Moving_changes_the_rotation_order_and_does_nothing_at_either_end()
    {
        await _admin.AddAsync("alpha", Form(), Caller);
        await _admin.AddAsync("beta", Form(), Caller);

        await _admin.MoveAsync("beta", up: true, Caller);
        Assert.Equal(["beta", "alpha"], _roster.Current.Rotation.Select(p => p.Name));
        Assert.Equal(("provider.moved", "beta"), (_audit.Entries.Last().Action, _audit.Entries.Last().Target));

        var audited = _audit.Entries.Count;
        await _admin.MoveAsync("beta", up: true, Caller);
        await _admin.MoveAsync("alpha", up: false, Caller);
        Assert.Equal(["beta", "alpha"], _store.Providers.Select(p => p.Name));
        Assert.Equal(audited, _audit.Entries.Count);
    }

    [Fact]
    public async Task Removing_needs_a_confirmation_then_takes_the_provider_out_of_rotation()
    {
        await _admin.AddAsync("alpha", Form(webhookSecret: "hook"), Caller);

        Assert.True((await _admin.RemoveAsync("alpha", confirmed: false, Caller)).Errors.ContainsKey("Confirm"));
        Assert.Single(_store.Providers);

        Assert.True((await _admin.RemoveAsync("alpha", confirmed: true, Caller)).Succeeded);
        Assert.Empty(_store.Providers);
        Assert.Empty(_roster.Current.Rotation);
        Assert.Null(_roster.FindReceiver("alpha"));
        Assert.Equal(("provider.removed", "alpha"), (_audit.Entries.Last().Action, _audit.Entries.Last().Target));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_limit_means_no_limit(string limit)
    {

        var result = await _admin.AddAsync("alpha", Form(limit: limit), Caller);

        Assert.True(result.Succeeded, string.Join(", ", result.Errors.Values));
        Assert.Null(_store.Providers.Single().Quota.Limit);
        Assert.Null(_roster.Current.Rotation.Single().Quota.Limit);
    }


    // PRV-017: sending domains per provider.
    private static ProviderForm WithDomains(string? domains) => Form() with { Domains = domains };

    [Fact]
    public async Task Sending_domains_are_split_lower_cased_deduplicated_and_stored()
    {

        var result = await _admin.AddAsync("alpha", WithDomains(" Alpha-Site.test, beta-site.test\n alpha-site.TEST ;mail.example-1.test "), Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(["alpha-site.test", "beta-site.test", "mail.example-1.test"], Assert.Single(_store.Providers).Domains);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public async Task No_sending_domains_means_any_domain(string? domains)
    {

        var result = await _admin.AddAsync("alpha", WithDomains(domains), Caller);

        Assert.True(result.Succeeded);
        Assert.Empty(Assert.Single(_store.Providers).Domains ?? []);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("user@alpha-site.test")]
    [InlineData("-bad.test")]
    [InlineData("bad-.test")]
    [InlineData("under_score.test")]
    [InlineData("alpha-site..test")]
    [InlineData("*.alpha-site.test")]
    [InlineData("émile.test")]
    public async Task A_sending_domain_that_is_not_a_domain_name_is_refused_naming_domains(string domain)
    {

        var result = await _admin.AddAsync("alpha", WithDomains("alpha-site.test " + domain), Caller);

        Assert.False(result.Succeeded);
        Assert.Contains("Domains", result.Errors.Keys);
        Assert.Empty(_store.Providers);
    }

    [Fact]
    public async Task Too_long_a_label_or_name_or_too_many_domains_is_refused()
    {

        Assert.Contains("Domains", (await _admin.AddAsync("alpha", WithDomains(new string('a', 64) + ".test"), Caller)).Errors.Keys);
        Assert.Contains("Domains", (await _admin.AddAsync("alpha", WithDomains(string.Join('.', Enumerable.Repeat(new string('a', 60), 5))), Caller)).Errors.Keys);
        Assert.Contains("Domains", (await _admin.AddAsync("alpha", WithDomains(string.Join(' ', Enumerable.Range(1, 51).Select(i => $"d{i}.test"))), Caller)).Errors.Keys);
        Assert.True((await _admin.AddAsync("alpha", WithDomains(string.Join(' ', Enumerable.Range(1, 50).Select(i => $"d{i}.test"))), Caller)).Succeeded);
    }

    [Fact]
    public async Task Editing_a_provider_replaces_its_sending_domains_and_rotation_uses_them_at_once()
    {
        await _admin.AddAsync("alpha", WithDomains("alpha-site.test"), Caller);

        var result = await _admin.UpdateAsync("alpha", WithDomains("beta-site.test"), Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(["beta-site.test"], Assert.Single(_store.Providers).Domains);
        Assert.Equal(["beta-site.test"], _roster.Current.Domains["alpha"]);
    }

    // PRV-028: at most 2 providers per sending domain.
    [Fact]
    public async Task A_domain_listed_by_two_providers_is_refused_on_a_third_and_nothing_changes()
    {
        var gamma = new FakeProviderAdapter("gamma");
        var admin = new ProviderAdmin(_store, new ProviderRoster(_store, [_alpha, _beta, gamma]), [_alpha, _beta, gamma], _audit, TimeProvider.System);
        Assert.True((await admin.AddAsync("alpha", WithDomains("shared.test one.test"), Caller)).Succeeded);
        Assert.True((await admin.AddAsync("beta", WithDomains("shared.test"), Caller)).Succeeded);
        var audited = _audit.Entries.Count;

        var added = await admin.AddAsync("gamma", WithDomains("other.test Shared.test"), Caller);

        Assert.False(added.Succeeded);
        var error = added.Errors["Domains"];
        Assert.Contains("shared.test", error);
        Assert.Contains("alpha", error);
        Assert.Contains("beta", error);
        Assert.Equal(["alpha", "beta"], _store.Providers.Select(p => p.Name));
        Assert.Equal(audited, _audit.Entries.Count);

        Assert.True((await admin.AddAsync("gamma", WithDomains("one.test"), Caller)).Succeeded);
        var edited = await admin.UpdateAsync("gamma", WithDomains("one.test shared.test"), Caller);
        Assert.False(edited.Succeeded);
        Assert.Contains("Domains", edited.Errors.Keys);
        Assert.Equal(["one.test"], _store.Providers.Single(p => p.Name == "gamma").Domains);
    }

    [Fact]
    public async Task A_provider_may_keep_a_domain_it_shares_with_one_other_when_it_is_edited()
    {
        await _admin.AddAsync("alpha", WithDomains("shared.test"), Caller);
        await _admin.AddAsync("beta", WithDomains("shared.test"), Caller);

        var result = await _admin.UpdateAsync("alpha", WithDomains("shared.test extra.test") with { Limit = "50" }, Caller);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task An_optional_field_may_be_left_empty_is_not_stored_then_and_is_kept_on_an_edit()
    {
        var domainType = new FakeDomainAdapter("gamma");
        var admin = new ProviderAdmin(_store, new ProviderRoster(_store, [domainType]), [domainType], _audit, TimeProvider.System);
        static ProviderForm Typed(string? apiKey, string? domainKey) =>
            new(new Dictionary<string, string?> { ["ApiKey"] = apiKey, ["DomainKey"] = domainKey }, "100", "Monthly", null);

        Assert.True((await admin.AddAsync("gamma", Typed("send-key", ""), Caller)).Succeeded);
        Assert.False(_store.Providers.Single().Values.ContainsKey("DomainKey"));

        Assert.True((await admin.UpdateAsync("gamma", Typed("", "domain-key"), Caller)).Succeeded);
        Assert.Equal("domain-key", _store.Providers.Single().Values["DomainKey"]);

        Assert.True((await admin.UpdateAsync("gamma", Typed("", ""), Caller)).Succeeded);
        Assert.Equal(("send-key", "domain-key"), (_store.Providers.Single().Values["ApiKey"], _store.Providers.Single().Values["DomainKey"]));

        var refused = await admin.UpdateAsync("gamma", Typed("", "bad\nkey"), Caller);
        Assert.True(refused.Errors.ContainsKey("DomainKey"));
    }

    // PRV-021: keys are checked with the provider when a provider is saved.
    [Fact]
    public async Task A_key_the_provider_refuses_refuses_the_form_naming_the_field_and_stores_nothing()
    {
        var result = await _admin.AddAsync("alpha", Form(apiKey: FakeProviderAdapter.RefusedByProvider), Caller);

        Assert.False(result.Succeeded);
        Assert.Contains("refused", result.Errors["ApiKey"]);
        Assert.Empty(_store.Providers);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task A_key_that_works_is_saved_and_the_change_says_it_was_checked()
    {
        var result = await _admin.AddAsync("alpha", Form(), Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(KeyCheckOutcome.Works, result.KeyCheck?.Outcome);
        Assert.Single(_alpha.KeyChecks);
    }

    [Fact]
    public async Task A_provider_that_cannot_be_reached_is_still_saved_and_the_change_says_so()
    {
        var result = await _admin.AddAsync("alpha", Form(apiKey: FakeProviderAdapter.Unreachable), Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(KeyCheckOutcome.Unreachable, result.KeyCheck?.Outcome);
        Assert.Single(_store.Providers);
    }

    [Fact]
    public async Task An_edit_checks_the_keys_only_when_a_credential_was_typed()
    {
        await _admin.AddAsync("alpha", Form(), Caller);
        _alpha.KeyChecks.Clear();

        var limitOnly = await _admin.UpdateAsync("alpha", Form(apiKey: "", limit: "50"), Caller);
        var newKey = await _admin.UpdateAsync("alpha", Form(apiKey: "key-2"), Caller);
        var refused = await _admin.UpdateAsync("alpha", Form(apiKey: FakeProviderAdapter.RefusedByProvider), Caller);

        Assert.Null(limitOnly.KeyCheck);
        Assert.Equal(KeyCheckOutcome.Works, newKey.KeyCheck?.Outcome);
        Assert.Equal(2, _alpha.KeyChecks.Count);
        Assert.False(refused.Succeeded);
        Assert.Equal("key-2", _store.Providers.Single().Values["ApiKey"]);
    }

    [Fact]
    public void Several_checks_combine_to_the_first_refusal_then_unreachable_then_unsupported()
    {
        var refused = KeyCheck.Refused("DomainKey", "no");
        var unreachable = KeyCheck.Unreachable("down");

        Assert.Same(refused, KeyCheck.Combine(KeyCheck.Works, unreachable, refused));
        Assert.Same(unreachable, KeyCheck.Combine(KeyCheck.Unsupported, unreachable));
        Assert.Equal(KeyCheckOutcome.Unsupported, KeyCheck.Combine(KeyCheck.Works, KeyCheck.Unsupported).Outcome);
        Assert.Equal(KeyCheckOutcome.Works, KeyCheck.Combine(KeyCheck.Works, KeyCheck.Works).Outcome);
    }
}
