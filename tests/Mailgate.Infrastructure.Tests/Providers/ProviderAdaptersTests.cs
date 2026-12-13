using Mailgate.Core.Providers;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>PRV-005, PRV-006, PRV-019: every real adapter describes itself and is built from the values the Providers page stores.</summary>
public class ProviderAdaptersTests
{
    private const string Sender = "no-reply@mail.example.test";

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
            ["sweego"] = (100, "Daily"),
            ["ahasend"] = (1000, "Monthly"),
            ["maileroo"] = (3000, "Monthly"),
            ["postmark"] = (100, "Monthly"),
            ["smtp"] = (null, "Daily"),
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
        foreach (var field in adapter.Fields.Where(f => f.Choices is null && !f.Optional)) // an optional field may be empty (PRV-020)
        {
            var values = Valid(adapter);
            values[field.Key] = "";

            var error = Assert.Throws<ArgumentException>(() => adapter.CreateSender(values, Sender));

            Assert.DoesNotContain("not-a-real-value", error.Message);
            Assert.DoesNotContain("Mailgate:", error.Message);
        }

        Assert.Throws<ArgumentException>(() => adapter.CreateSender(Valid(adapter), "not an address"));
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
    public void Providers_the_owner_removed_are_not_offered(string name) =>
        Assert.DoesNotContain(All, a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Smtp_refuses_an_encryption_that_is_not_one_of_its_choices()
    {
        var smtp = Adapter("smtp");
        var values = Valid(smtp);
        values["Security"] = "None";

        Assert.Contains("security", Assert.Throws<ArgumentException>(() => smtp.CreateSender(values, Sender)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_adapter_with_webhooks_builds_its_receiver_and_smtp_has_none(string name)
    {
        var adapter = Adapter(name);
        if (!adapter.HasWebhooks)
        {
            Assert.Equal("smtp", name);
            Assert.Throws<ArgumentException>(() => adapter.CreateReceiver("anything"));
            return;
        }

        var secret = name switch
        {
            "resend" => "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw",
            "sweego" => "c2VjcmV0LWZvci10ZXN0cy1vbmx5LW5vdC1yZWFsLXNlY3JldC1mb3ItdGVzdHM=",
            "ahasend" => "aha-whsec-not-a-real-secret",
            _ => "not-a-real-secret",
        };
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

    [Fact]
    public void Smtp_asks_for_host_port_security_user_name_and_password_and_offers_only_encrypted_choices()
    {
        var smtp = Adapter("smtp");

        Assert.Equal(["Host", "Port", "Security", "UserName", "Password"], smtp.Fields.Select(f => f.Key));
        Assert.Equal(["Password"], smtp.Fields.Where(f => f.Secret).Select(f => f.Key));
        Assert.Equal(["SSL/TLS", "STARTTLS"], smtp.Fields.Single(f => f.Key == "Security").Choices);
        Assert.False(smtp.HasWebhooks);
        Assert.Equal("smtp", smtp.CreateSender(Valid(smtp), Sender).Name);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("70000")]
    public void Smtp_refuses_a_port_that_is_not_a_number_from_1_to_65535(string port)
    {
        var smtp = Adapter("smtp");
        var values = Valid(smtp);
        values["Port"] = port;

        Assert.Contains("port", Assert.Throws<ArgumentException>(() => smtp.CreateSender(values, Sender)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_smtp_server_is_generic_and_names_no_particular_company()
    {
        var smtp = Adapter("smtp");
        var text = string.Join(" ", smtp.Fields.Select(f => f.Label + " " + f.Hint)) + " " + smtp.DisplayName;

        Assert.DoesNotContain("ionos", text, StringComparison.OrdinalIgnoreCase);
        Assert.False(smtp.SuggestedQuota.HasLimit);
    }

    [Fact]
    public void Adapters_say_whether_they_set_up_domains_and_only_some_have_an_optional_domain_setup_key()
    {
        Assert.Equal(
            ["ahasend", "brevo", "maileroo", "mailjet", "postmark", "resend"],
            All.Where(a => a.CanSetUpDomains).Select(a => a.Name).Order());
        Assert.Equal(
            ["ahasend", "maileroo", "postmark", "resend"],
            All.Where(a => a.Fields.Any(f => f.Optional)).Select(a => a.Name).Order());
        Assert.All(All.SelectMany(a => a.Fields).Where(f => f.Optional), f =>
        {
            Assert.Equal(HttpProviderAdapter.DomainKeyField, f.Key);
            Assert.True(f.Secret);
        });
    }

    [Theory]
    [InlineData("resend")]
    [InlineData("postmark")]
    [InlineData("ahasend")]
    [InlineData("maileroo")]
    public void A_provider_with_a_domain_setup_key_sets_up_domains_only_once_the_key_is_stored(string name)
    {
        var adapter = Adapter(name);
        var values = Valid(adapter);
        values.Remove(HttpProviderAdapter.DomainKeyField);

        Assert.Null(adapter.CreateDomainSetup(values));
        Assert.NotNull(adapter.CreateSender(values, Sender));
        values[HttpProviderAdapter.DomainKeyField] = "not-a-real-domain-key";
        Assert.NotNull(adapter.CreateDomainSetup(values));
    }

    [Fact]
    public void Dashboard_only_providers_have_no_domain_setup()
    {
        foreach (var name in new[] { "sweego", "smtp" })
        {
            Assert.False(Adapter(name).CanSetUpDomains);
            Assert.Null(Adapter(name).CreateDomainSetup(Valid(Adapter(name))));
        }
    }
}
