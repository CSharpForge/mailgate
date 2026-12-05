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
}
