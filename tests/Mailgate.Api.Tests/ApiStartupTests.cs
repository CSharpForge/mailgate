using System.Net.Http.Json;
using Mailgate.Core.Queue;

namespace Mailgate.Api.Tests;

public class ApiStartupTests
{
    private static string AllMessages(Exception ex)
    {
        var text = new System.Text.StringBuilder();
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            text.AppendLine(e.Message);
            if (e.InnerException is null)
            {
                break;
            }
        }

        return text.ToString();
    }

    private static Exception StartFails(MailgateFactory factory)
    {
        using (factory)
        {
            return Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        }
    }

    [Fact]
    public void Refuses_to_start_when_no_provider_is_configured()
    {
        var error = StartFails(new MailgateFactory { ConfigureProviders = false });

        Assert.Contains("No providers are configured", AllMessages(error));
    }

    [Fact]
    public void Refuses_to_start_when_a_configured_provider_has_no_adapter()
    {
        var error = StartFails(new MailgateFactory { RegisterProvider = false });

        var text = AllMessages(error);
        Assert.Contains("'test'", text);
        Assert.Contains("no adapter", text);
    }

    [Fact]
    public void Refuses_to_start_when_a_site_key_hash_is_malformed()
    {
        var error = StartFails(new MailgateFactory { SiteAHash = "not-a-hash" });

        Assert.Contains("site-a", AllMessages(error));
    }

    [Fact]
    public async Task With_the_worker_disabled_a_posted_message_stays_queued()
    {
        using var factory = new MailgateFactory { WorkerEnabled = false };
        using var client = factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hi", textBody = "Hi" }),
        };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
        await client.SendAsync(request);

        await Task.Delay(500); // several idle cycles of a running worker (50 ms each)

        Assert.Equal(MessageStatus.Queued, Assert.Single(factory.Queue.Messages).Status);
        Assert.Empty(factory.Provider.Received);
    }

    private static MailgateFactory BrevoFactory(bool withKey, bool withSender)
    {
        var factory = new MailgateFactory { ConfigureProviders = false, RegisterProvider = false };
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Name"] = "brevo";
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Limit"] = "300";
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Window"] = "Daily";
        if (withKey)
        {
            factory.ExtraSettings["Mailgate:Brevo:ApiKey"] = "not-a-real-brevo-key-for-tests";
        }

        if (withSender)
        {
            factory.ExtraSettings["Mailgate:Sender:Address"] = "no-reply@mail.example.test";
        }

        return factory;
    }

    [Fact]
    public void Brevo_in_the_rotation_without_an_api_key_refuses_to_start_and_names_the_setting()
    {
        var error = StartFails(BrevoFactory(withKey: false, withSender: true));

        Assert.Contains("Mailgate:Brevo:ApiKey", AllMessages(error));
    }

    [Fact]
    public void Brevo_in_the_rotation_without_a_sender_address_refuses_to_start_and_names_the_setting()
    {
        var error = StartFails(BrevoFactory(withKey: true, withSender: false));

        Assert.Contains("Mailgate:Sender:Address", AllMessages(error));
    }

    [Fact]
    public void Brevo_in_the_rotation_with_both_settings_starts()
    {
        using var factory = BrevoFactory(withKey: true, withSender: true);

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    public static TheoryData<string, string, string> ProviderSettings() => new()
    {
        { "resend", "Mailgate:Resend:ApiKey", "Mailgate:Sender:Address" },
        { "mailjet", "Mailgate:Mailjet:ApiKey", "Mailgate:Mailjet:SecretKey" },
        { "mailjet", "Mailgate:Mailjet:SecretKey", "Mailgate:Sender:Address" },
        { "mailtrap", "Mailgate:Mailtrap:ApiToken", "Mailgate:Sender:Address" },
        { "smtp2go", "Mailgate:Smtp2go:ApiKey", "Mailgate:Sender:Address" },
        { "smtp2go", "Mailgate:Sender:Address", "Mailgate:Smtp2go:ApiKey" },
        { "mailgun", "Mailgate:Mailgun:ApiKey", "Mailgate:Mailgun:Domain" },
        { "mailgun", "Mailgate:Mailgun:Domain", "Mailgate:Sender:Address" },
        { "mailgun", "Mailgate:Sender:Address", "Mailgate:Mailgun:ApiKey" },
        { "elasticemail", "Mailgate:ElasticEmail:ApiKey", "Mailgate:Sender:Address" },
        { "elasticemail", "Mailgate:Sender:Address", "Mailgate:ElasticEmail:ApiKey" },
        { "mailersend", "Mailgate:MailerSend:ApiToken", "Mailgate:Sender:Address" },
        { "mailersend", "Mailgate:Sender:Address", "Mailgate:MailerSend:ApiToken" },
    };

    private static readonly Dictionary<string, string> AllCredentials = new()
    {
        ["Mailgate:Sender:Address"] = "no-reply@mail.example.test",
        ["Mailgate:Resend:ApiKey"] = "not-a-real-key-for-tests",
        ["Mailgate:Mailjet:ApiKey"] = "not-a-real-key-for-tests",
        ["Mailgate:Mailjet:SecretKey"] = "not-a-real-secret-for-tests",
        ["Mailgate:Mailtrap:ApiToken"] = "not-a-real-token-for-tests",
        ["Mailgate:Smtp2go:ApiKey"] = "not-a-real-key-for-tests",
        ["Mailgate:Mailgun:ApiKey"] = "not-a-real-key-for-tests",
        ["Mailgate:Mailgun:Domain"] = "mail.example.test",
        ["Mailgate:ElasticEmail:ApiKey"] = "not-a-real-key-for-tests",
        ["Mailgate:MailerSend:ApiToken"] = "not-a-real-token-for-tests",
    };

    private static MailgateFactory ProviderFactory(string provider, string? omit)
    {
        var factory = new MailgateFactory { ConfigureProviders = false, RegisterProvider = false };
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Name"] = provider;
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Limit"] = "100";
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Window"] = "Daily";
        foreach (var (key, value) in AllCredentials.Where(c => c.Key != omit))
        {
            factory.ExtraSettings[key] = value;
        }

        return factory;
    }

    [Theory]
    [MemberData(nameof(ProviderSettings))]
    public void A_provider_in_the_rotation_without_one_of_its_settings_refuses_to_start_and_names_it(string provider, string omitted, string _)
    {
        var error = StartFails(ProviderFactory(provider, omitted));

        Assert.Contains(omitted, AllMessages(error));
    }

    [Theory]
    [InlineData("resend")]
    [InlineData("mailjet")]
    [InlineData("mailtrap")]
    [InlineData("smtp2go")]
    [InlineData("mailgun")]
    [InlineData("elasticemail")]
    [InlineData("mailersend")]
    public void A_provider_in_the_rotation_with_all_its_settings_starts(string provider)
    {
        using var factory = ProviderFactory(provider, omit: null);

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    [Fact]
    public void All_providers_can_be_in_the_rotation_together()
    {
        using var factory = new MailgateFactory { ConfigureProviders = false, RegisterProvider = false };
        var names = new[] { "brevo", "mailjet", "mailtrap", "resend", "smtp2go", "mailgun", "elasticemail", "mailersend" };
        for (var i = 0; i < names.Length; i++)
        {
            factory.ExtraSettings[$"Mailgate:Rotation:Providers:{i}:Name"] = names[i];
            factory.ExtraSettings[$"Mailgate:Rotation:Providers:{i}:Limit"] = "100";
            factory.ExtraSettings[$"Mailgate:Rotation:Providers:{i}:Window"] = "Daily";
        }

        factory.ExtraSettings["Mailgate:Brevo:ApiKey"] = "not-a-real-key-for-tests";
        foreach (var (key, value) in AllCredentials)
        {
            factory.ExtraSettings[key] = value;
        }

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("AU")]
    [InlineData("europe")]
    public void An_unknown_mailgun_region_refuses_to_start_and_names_the_setting(string region)
    {
        var factory = ProviderFactory("mailgun", omit: null);
        factory.ExtraSettings["Mailgate:Mailgun:Region"] = region;

        var error = StartFails(factory);

        Assert.Contains("Mailgate:Mailgun:Region", AllMessages(error));
    }

    [Theory]
    [InlineData("EU")]
    [InlineData("us")]
    public void A_known_mailgun_region_starts(string region)
    {
        using var factory = ProviderFactory("mailgun", omit: null);
        factory.ExtraSettings["Mailgate:Mailgun:Region"] = region;

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("plainsecret")]
    [InlineData("whsec_not base64!!")]
    public void An_invalid_resend_signing_secret_refuses_to_start_and_names_the_setting(string secret)
    {
        using var factory = ProviderFactory("resend", omit: null);
        factory.ExtraSettings["Mailgate:Webhooks:Resend:SigningSecret"] = secret;

        var error = StartFails(factory);

        Assert.Contains("Mailgate:Webhooks:Resend:SigningSecret", AllMessages(error));
    }

    [Fact]
    public void A_valid_resend_signing_secret_starts()
    {
        using var factory = ProviderFactory("resend", omit: null);
        factory.ExtraSettings["Mailgate:Webhooks:Resend:SigningSecret"] = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("Mailgate:Access:AllowedNetworks", "not-an-address")]
    [InlineData("Mailgate:Access:AllowedNetworks", "10.0.0.0/33")]
    [InlineData("Mailgate:Access:TrustedProxies", "nope")]
    public void An_invalid_network_setting_refuses_to_start_and_names_the_setting_and_the_entry(string setting, string entry)
    {
        var factory = new MailgateFactory();
        factory.ExtraSettings[$"{setting}:0"] = entry;

        var error = StartFails(factory);

        var text = AllMessages(error);
        Assert.Contains(setting, text);
        Assert.Contains(entry, text);
    }
}
