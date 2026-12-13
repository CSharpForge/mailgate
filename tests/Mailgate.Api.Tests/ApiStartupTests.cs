using Microsoft.Extensions.DependencyInjection;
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
    public async Task Starts_with_nothing_set_up_accepts_mail_and_keeps_it_queued_while_it_waits_for_a_provider()
    {
        using var factory = new MailgateFactory { SeedProviders = false, WorkerEnabled = true };
        using var client = factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hi", textBody = "Hi" }),
        };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);

        var response = await client.SendAsync(request);
        await Task.Delay(500); // several idle cycles of the worker (50 ms each)

        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        var message = Assert.Single(factory.Queue.Messages);
        Assert.Equal(MessageStatus.Queued, message.Status);
        Assert.Equal(0, message.Attempts);
        Assert.Equal(MessageDispatcher.NoProviderNote, message.LastError);
        Assert.Contains(factory.Logs.Lines, l => l.Contains("No provider is set up yet"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("00112233445566778899aabbccddeeff")]
    [InlineData("00112233445566778899aabbccddeeff00112233445566778899aabbccddeefg")]
    public void Refuses_to_start_without_a_valid_secrets_key_and_names_the_setting(string key)
    {
        var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Secrets:Key"] = key;

        var error = StartFails(factory);

        Assert.Contains("Mailgate:Secrets:Key", AllMessages(error));
    }

    // ALR-001: a Discord webhook setting that is not a Discord webhook URL stops the start, naming the setting but not its value.
    [Theory]
    [InlineData("http://discord.com/api/webhooks/1/not-a-real-token")]
    [InlineData("https://example.test/api/webhooks/1/not-a-real-token")]
    public void Refuses_to_start_with_a_webhook_url_that_is_not_discords(string url)
    {
        var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Alerts:DiscordWebhookUrl"] = url;

        var message = AllMessages(StartFails(factory));

        Assert.Contains("Mailgate:Alerts:DiscordWebhookUrl", message);
        Assert.DoesNotContain("not-a-real-token", message);
    }

    [Fact]
    public void Without_a_webhook_url_there_are_no_alerts()
    {
        using var factory = new MailgateFactory();
        using var _ = factory.CreateClient();

        Assert.False(factory.Services.GetRequiredService<Mailgate.Core.Alerts.IAlertSink>().Enabled);
    }

    [Fact]
    public void Old_provider_settings_are_ignored_with_a_warning_naming_each_section()
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Name"] = "brevo";
        factory.ExtraSettings["Mailgate:Rotation:Providers:0:Limit"] = "300";
        factory.ExtraSettings["Mailgate:Brevo:ApiKey"] = "not-a-real-key-for-tests";
        factory.ExtraSettings["Mailgate:Sender:Address"] = "old@example.test";
        factory.ExtraSettings["Mailgate:Webhooks:Brevo:Secret"] = "not-a-real-secret";

        using var client = factory.CreateClient();

        var warnings = factory.Logs.Lines.Where(l => l.Contains("is ignored: providers")).ToList();
        foreach (var section in new[] { "Mailgate:Rotation", "Mailgate:Brevo", "Mailgate:Sender", "Mailgate:Webhooks" })
        {
            Assert.Contains(warnings, w => w.Contains(section));
        }

        Assert.DoesNotContain(factory.Logs.Lines, l => l.Contains("not-a-real-key-for-tests") || l.Contains("not-a-real-secret"));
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
