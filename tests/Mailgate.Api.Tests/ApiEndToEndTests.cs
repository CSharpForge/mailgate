using System.Net.Http.Json;
using System.Text.Json;
using Mailgate.Api.Tests.Data;
using Mailgate.Core.Queue;

namespace Mailgate.Api.Tests;

/// <summary>The whole path: POST a message, the hosted worker sends it through a provider, GET shows it as Sent.</summary>
[Collection(SqlServerCollection.Name)]
public class ApiEndToEndTests(SqlServerFixture sql)
{
    private static async Task<Guid> PostAsync(HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hello", htmlBody = "<p>Hi</p>" }),
        };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<string> WaitForStatusAsync(HttpClient client, Guid id, string wanted)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var status = "";
        while (DateTime.UtcNow < deadline)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/emails/{id}");
            request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
            var response = await client.SendAsync(request);
            status = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString() ?? "";
            if (status == wanted)
            {
                return status;
            }

            await Task.Delay(50);
        }

        return status;
    }

    [Fact]
    public async Task The_worker_sends_a_posted_message_through_the_provider_without_any_further_request()
    {
        using var factory = new MailgateFactory { WorkerEnabled = true };
        using var client = factory.CreateClient();

        var id = await PostAsync(client);

        Assert.Equal("Sent", await WaitForStatusAsync(client, id, "Sent"));
        var sent = Assert.Single(factory.Provider.Received);
        Assert.Equal("user@example.test", sent.To);
        Assert.Equal("Site A", sent.FromName);
        Assert.Equal("test", factory.Queue.Messages.Single().Provider);
    }

    [Fact]
    public async Task A_failing_provider_is_retried_by_the_worker_until_it_works()
    {
        using var factory = new MailgateFactory { WorkerEnabled = true };
        factory.ExtraSettings["Mailgate:Retry:BaseDelaySeconds"] = "0.05";
        factory.ExtraSettings["Mailgate:Retry:MaxDelaySeconds"] = "0.2";
        using var client = factory.CreateClient();
        factory.Provider.Enqueue(SendResult.TransientFailure("timeout"));

        var id = await PostAsync(client);

        Assert.Equal("Sent", await WaitForStatusAsync(client, id, "Sent"));
        Assert.Equal(2, factory.Provider.Received.Count);
        Assert.Equal(1, factory.Queue.Messages.Single().Attempts);
    }

    [Fact]
    public async Task The_same_path_works_against_a_real_sql_server_with_migrations_applied_at_startup()
    {
        using var factory = new MailgateFactory { WorkerEnabled = true, UseInMemoryStores = false };
        factory.ExtraSettings["ConnectionStrings:Default"] = await sql.CreateDatabaseConnectionStringAsync();
        using var client = factory.CreateClient();

        var id = await PostAsync(client);

        Assert.Equal("Sent", await WaitForStatusAsync(client, id, "Sent"));
        Assert.Single(factory.Provider.Received);
    }
}
