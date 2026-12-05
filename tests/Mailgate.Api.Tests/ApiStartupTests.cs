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
}
