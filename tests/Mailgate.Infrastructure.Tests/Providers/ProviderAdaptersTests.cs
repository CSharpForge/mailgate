using Mailgate.Core.Providers;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>PRV-005, PRV-006, PRV-019, PRV-020: every real adapter describes itself and is built from the values the Providers page stores.</summary>
public class ProviderAdaptersTests
{
    private static readonly IReadOnlyList<IProviderAdapter> All = ProviderAdapters.All(() => new HttpClient());

    private static IProviderAdapter Adapter(string name) => All.Single(a => a.Name == name);

    private static Dictionary<string, string> Valid(IProviderAdapter adapter) => adapter.Fields.ToDictionary(
        f => f.Key,
        f => f.Choices?.First() ?? f.Key switch
        {
            "Domain" or "Host" => "mail.example.test",
            "Port" => "587",
            _ => "not-a-real-value-for-tests",
        });

    public static TheoryData<string> Names() => new(ProviderAdapters.All(() => new HttpClient()).Select(a => a.Name));

    [Fact]
    public void There_is_one_adapter_per_provider_with_its_documented_free_quota()
    {
        var quotas = All.ToDictionary(a => a.Name, a => (a.SuggestedQuota.Limit, a.SuggestedQuota.Window.ToString()));

        Assert.Equal(new Dictionary<string, (int?, string)>
        {
            ["brevo"] = (300, "Daily"),
            ["mailjet"] = (200, "Daily"),
            ["resend"] = (100, "Daily"),
            ["ahasend"] = (1000, "Monthly"),
            ["maileroo"] = (3000, "Monthly"),
            ["sendpulse"] = (50, "Hourly"),
            ["emailit"] = (100, "Daily"),
            ["zeptomail"] = (100, "Daily"),
        }, quotas);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_adapter_builds_a_sender_of_its_own_name_from_its_fields(string name)
    {
        var adapter = Adapter(name);

        var sender = adapter.CreateSender(Valid(adapter));

        Assert.Equal(name, sender.Name);
        Assert.Contains(adapter.Fields, f => f.Secret);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_missing_field_is_refused_without_quoting_any_value(string name)
    {
        var adapter = Adapter(name);
        foreach (var field in adapter.Fields.Where(f => f.Choices is null && !f.Optional)) // an optional field may be empty (PRV-020)
        {
            var values = Valid(adapter);
            values[field.Key] = "";

            var error = Assert.Throws<ArgumentException>(() => adapter.CreateSender(values));

            Assert.DoesNotContain("not-a-real-value", error.Message);
            Assert.DoesNotContain("Mailgate:", error.Message);
        }
    }

    [Theory]
    [InlineData("mailtrap")]
    [InlineData("mailgun")]
    [InlineData("mailersend")]
    public void Providers_whose_free_plan_allows_only_one_sending_domain_are_not_offered(string name)
    {
        Assert.DoesNotContain(All, a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("elasticemail")]
    [InlineData("smtp2go")]
    [InlineData("sweego")]
    [InlineData("postmark")]
    [InlineData("smtp")]
    public void Providers_the_owner_removed_are_not_offered(string name) =>
        Assert.DoesNotContain(All, a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    public static TheoryData<string> NamesWithWebhooks() => new(ProviderAdapters.All(() => new HttpClient()).Where(a => a.HasWebhooks).Select(a => a.Name));

    [Fact]
    public void Only_sendpulse_has_no_webhooks_and_asks_for_no_webhook_secret()
    {
        Assert.Equal(["sendpulse"], All.Where(a => !a.HasWebhooks).Select(a => a.Name));
        Assert.Null(Adapter("sendpulse").WebhookSecretHint);
    }

    // SPL-012
    [Fact]
    public void Sendpulse_asks_for_its_api_key_only_and_offers_no_domain_setup()
    {
        var adapter = Adapter("sendpulse");

        var field = Assert.Single(adapter.Fields);
        Assert.Equal(("ApiKey", true, false), (field.Key, field.Secret, field.Optional));
        Assert.False(adapter.CanSetUpDomains);
        Assert.Null(adapter.CreateDomainSetup(Valid(adapter)));
    }

    [Theory]
    [MemberData(nameof(NamesWithWebhooks))]
    public void Each_adapter_with_webhooks_builds_its_receiver(string name)
    {
        var adapter = Adapter(name);

        var secret = name switch
        {
            "resend" => "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw",
            "ahasend" => "aha-whsec-not-a-real-secret",
            "emailit" => "whsec_0000000000000000000000000000000000000000000000000000000000000001",
            _ => "not-a-real-secret",
        };
        Assert.Equal(name, adapter.CreateReceiver(secret).Provider);
        Assert.False(string.IsNullOrWhiteSpace(adapter.WebhookSecretHint));
    }

    // EIT-011
    [Fact]
    public void Emailit_asks_for_its_api_key_and_an_optional_domain_setup_key()
    {
        var adapter = Adapter("emailit");

        Assert.Equal(
            [("ApiKey", true, false), (HttpProviderAdapter.DomainKeyField, true, true)],
            adapter.Fields.Select(f => (f.Key, f.Secret, f.Optional)));
        Assert.True(adapter.HasWebhooks);
        Assert.Contains("whsec_", adapter.WebhookSecretHint);
    }

    // ZPM-010
    [Fact]
    public async Task Zeptomail_asks_for_its_data_center_and_token_and_offers_no_domain_setup_or_key_check()
    {
        var adapter = Adapter("zeptomail");

        Assert.Equal(
            [("DataCenter", false, false), ("ApiKey", true, false)],
            adapter.Fields.Select(f => (f.Key, f.Secret, f.Optional)));
        Assert.Equal(["us", "eu", "in", "au", "jp", "ca", "uk", "ae", "sg", "sa"], adapter.Fields[0].Choices);
        Assert.False(adapter.CanSetUpDomains);
        Assert.Null(adapter.CreateDomainSetup(Valid(adapter)));
        Assert.Equal(KeyCheckOutcome.Unsupported, (await adapter.CheckKeysAsync(Valid(adapter))).Outcome);
        Assert.True(adapter.HasWebhooks);
        Assert.Contains("X-Webhook-Token", adapter.WebhookSecretHint);
    }

    // ZPM-011
    [Theory]
    [InlineData("us", "https://cpaas.zoho.com/v1.1/email")]
    [InlineData("", "https://cpaas.zoho.com/v1.1/email")]
    [InlineData("eu", "https://cpaas.zoho.eu/v1.1/email")]
    [InlineData("in", "https://cpaas.zoho.in/v1.1/email")]
    [InlineData("au", "https://cpaas.zoho.com.au/v1.1/email")]
    [InlineData("jp", "https://cpaas.zoho.jp/v1.1/email")]
    [InlineData("ca", "https://cpaas.zohocloud.ca/v1.1/email")]
    [InlineData("uk", "https://cpaas.zoho.uk/v1.1/email")]
    [InlineData("ae", "https://cpaas.zoho.ae/v1.1/email")]
    [InlineData("sg", "https://cpaas.zoho.sg/v1.1/email")]
    [InlineData("sa", "https://cpaas.zoho.sa/v1.1/email")]
    public async Task Zeptomails_data_center_picks_its_api_host(string dataCenter, string url)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.Created) { Content = new StringContent("{}") });
        var adapter = ProviderAdapters.All(() => new HttpClient(handler)).Single(a => a.Name == "zeptomail");

        await adapter.CreateSender(new Dictionary<string, string> { ["DataCenter"] = dataCenter, ["ApiKey"] = "not-a-real-token" })
            .SendAsync(new Mailgate.Core.Queue.OutgoingEmail("user@example.test", "Site", null, "Hi", null, "Hi", "no-reply@mail.example.test"));

        Assert.Equal(url, Assert.Single(handler.Requests).RequestUri?.ToString());
    }

    // ZPM-011
    [Fact]
    public void An_unknown_zeptomail_data_center_is_refused_naming_the_setting()
    {
        var error = Assert.Throws<ArgumentException>(() => Adapter("zeptomail").CreateSender(new Dictionary<string, string> { ["DataCenter"] = "mars", ["ApiKey"] = "not-a-real-token" }));

        Assert.Contains("data center", error.Message);
        Assert.DoesNotContain("not-a-real-token", error.Message);
    }

    [Theory]
    [InlineData("plainsecret")]
    [InlineData("whsec_not base64!!")]
    public void An_invalid_resend_signing_secret_is_refused(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => Adapter("resend").CreateReceiver(secret));

        Assert.DoesNotContain(secret, error.Message);
    }

    [Fact]
    public void Adapters_say_whether_they_set_up_domains_and_only_some_have_an_optional_domain_setup_key()
    {
        Assert.Equal(
            ["ahasend", "brevo", "emailit", "maileroo", "mailjet", "resend"],
            All.Where(a => a.CanSetUpDomains).Select(a => a.Name).Order());
        Assert.Equal(
            ["ahasend", "emailit", "maileroo", "resend"],
            All.Where(a => a.Fields.Any(f => f.Optional)).Select(a => a.Name).Order());
        Assert.All(All.SelectMany(a => a.Fields).Where(f => f.Optional), f =>
        {
            Assert.Equal(HttpProviderAdapter.DomainKeyField, f.Key);
            Assert.True(f.Secret);
        });
    }

    [Theory]
    [InlineData("resend")]
    [InlineData("ahasend")]
    [InlineData("maileroo")]
    [InlineData("emailit")]
    public void A_provider_with_a_domain_setup_key_sets_up_domains_only_once_the_key_is_stored(string name)
    {
        var adapter = Adapter(name);
        var values = Valid(adapter);
        values.Remove(HttpProviderAdapter.DomainKeyField);

        Assert.Null(adapter.CreateDomainSetup(values));
        Assert.NotNull(adapter.CreateSender(values));
        values[HttpProviderAdapter.DomainKeyField] = "not-a-real-domain-key";
        Assert.NotNull(adapter.CreateDomainSetup(values));
    }

}
