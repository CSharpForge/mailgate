using System.Net;
using System.Text.Json;

namespace Mailgate.Api.Tests;

public class HealthTests
{
    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string? from = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/healthz");
        if (from is not null)
        {
            request.Headers.Add(SimulatedCallerStartupFilter.Header, from);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    public async Task It_answers_200_ok_when_the_database_answers()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();

        var response = await GetAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"status":"ok"}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task It_answers_503_unavailable_with_no_detail_when_the_database_does_not()
    {
        using var factory = new MailgateFactory { DatabaseHealthy = false };
        using var client = factory.CreateClient();

        var response = await GetAsync(client);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("""{"status":"unavailable"}""", body);
        Assert.DoesNotContain("database", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task It_needs_no_api_key_but_is_closed_to_callers_outside_the_allowed_networks()
    {
        using var factory = new MailgateFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "127.0.0.1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(client, "203.0.113.5")).StatusCode);
    }

    [Fact]
    public async Task It_is_not_part_of_the_published_api_description()
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:OpenApi:Enabled"] = "true";
        using var client = factory.CreateClient();

        var json = await client.GetStringAsync("/openapi/v1.json");

        Assert.DoesNotContain("healthz", json);
        Assert.Equal(2, JsonDocument.Parse(json).RootElement.GetProperty("paths").EnumerateObject().Count());
    }
}
