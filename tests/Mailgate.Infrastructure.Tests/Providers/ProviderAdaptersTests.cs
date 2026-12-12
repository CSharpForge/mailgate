using Mailgate.Core.Providers;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>PRV-005, PRV-006: every real adapter describes itself and is built from the values the Providers page stores.</summary>
public class ProviderAdaptersTests
{
    private const string Sender = "no-reply@mail.example.test";

    private static readonly IReadOnlyList<IProviderAdapter> All = ProviderAdapters.All(() => new HttpClient());

    private static IProviderAdapter Adapter(string name) => All.Single(a => a.Name == name);

    private static Dictionary<string, string> Valid(IProviderAdapter adapter) => adapter.Fields.ToDictionary(
        f => f.Key,
        f => f.Choices?.First() ?? (f.Key == "Domain" ? "mail.example.test" : "not-a-real-value-for-tests"));

    public static TheoryData<string> Names() => new(ProviderAdapters.All(() => new HttpClient()).Select(a => a.Name));

    [Fact]
    public void There_is_one_adapter_per_provider_with_its_documented_free_quota()
    {
        var quotas = All.ToDictionary(a => a.Name, a => (a.SuggestedQuota.Limit, a.SuggestedQuota.Window.ToString()));

        Assert.Equal(new Dictionary<string, (int, string)>
        {
            ["brevo"] = (300, "Daily"),
            ["mailjet"] = (200, "Daily"),
            ["mailtrap"] = (150, "Daily"),
            ["resend"] = (100, "Daily"),
            ["smtp2go"] = (1000, "Monthly"),
            ["mailgun"] = (100, "Daily"),
            ["elasticemail"] = (100, "Daily"),
            ["mailersend"] = (16, "Daily"),
        }, quotas);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_adapter_builds_a_sender_of_its_own_name_from_its_fields(string name)
    {
        var adapter = Adapter(name);

        var sender = adapter.CreateSender(Valid(adapter), Sender);

        Assert.Equal(name, sender.Name);
        Assert.Contains(adapter.Fields, f => f.Secret);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_missing_field_or_from_address_is_refused_without_quoting_any_value(string name)
    {
        var adapter = Adapter(name);
        foreach (var field in adapter.Fields.Where(f => f.Choices is null))
        {
            var values = Valid(adapter);
            values[field.Key] = "";

            var error = Assert.Throws<ArgumentException>(() => adapter.CreateSender(values, Sender));

            Assert.DoesNotContain("not-a-real-value", error.Message);
            Assert.DoesNotContain("Mailgate:", error.Message);
        }

        Assert.Throws<ArgumentException>(() => adapter.CreateSender(Valid(adapter), "not an address"));
    }

    [Fact]
    public void Mailgun_offers_the_us_and_eu_regions_and_refuses_another()
    {
        var mailgun = Adapter("mailgun");
        var values = Valid(mailgun);
        values["Region"] = "AU";

        Assert.Equal(["US", "EU"], mailgun.Fields.Single(f => f.Key == "Region").Choices);
        Assert.Contains("Mailgun region", Assert.Throws<ArgumentException>(() => mailgun.CreateSender(values, Sender)).Message);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_adapter_with_webhooks_builds_its_receiver_and_elastic_email_has_none(string name)
    {
        var adapter = Adapter(name);
        if (!adapter.HasWebhooks)
        {
            Assert.Equal("elasticemail", name);
            Assert.Throws<ArgumentException>(() => adapter.CreateReceiver("anything"));
            return;
        }

        var secret = name == "resend" ? "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw" : "not-a-real-secret";
        Assert.Equal(name, adapter.CreateReceiver(secret).Provider);
        Assert.False(string.IsNullOrWhiteSpace(adapter.WebhookSecretHint));
    }

    [Theory]
    [InlineData("plainsecret")]
    [InlineData("whsec_not base64!!")]
    public void An_invalid_resend_signing_secret_is_refused(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => Adapter("resend").CreateReceiver(secret));

        Assert.DoesNotContain(secret, error.Message);
    }
}
