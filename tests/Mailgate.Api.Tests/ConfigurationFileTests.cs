using System.Net;
using System.Net.Http.Json;
using Mailgate.Core.Sites;

namespace Mailgate.Api.Tests;

public class ConfigurationFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mailgate-config-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteConfig(string json)
    {
        var path = Path.Combine(_dir, "mailgate.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string SiteJson(string id, string key, string? displayName = null) => $$"""
        {
          "Mailgate": {
            "Sites": [
              { "Id": "{{id}}", "DisplayName": "{{displayName ?? id}}", "ApiKeySha256": "{{ApiKeyAuthenticator.Hash(key)}}", "RatePerMinute": 50, "FromAddress": "no-reply@{{id}}.test" }
            ]
          }
        }
        """;

    private static async Task<HttpStatusCode> PostAsync(HttpClient client, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hi", textBody = "Hi" }),
        };
        request.Headers.Add("X-Api-Key", key);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task Sites_given_only_in_the_file_work()
    {
        // The test host defines sites 0 to 2; the file defines a site at index 3 by listing four entries.
        var json = $$"""
            {
              "Mailgate": {
                "Sites": [
                  { "Id": "site-a", "DisplayName": "Site A", "ApiKeySha256": "{{ApiKeyAuthenticator.Hash(MailgateFactory.KeyA)}}", "RatePerMinute": 100, "ReplyTo": "reply-a@example.test", "FromAddress": "no-reply@mail.example.test" },
                  { "Id": "site-b", "DisplayName": "Site B", "ApiKeySha256": "{{ApiKeyAuthenticator.Hash(MailgateFactory.KeyB)}}", "RatePerMinute": 100, "FromAddress": "no-reply@mail.example.test" },
                  { "Id": "site-limited", "DisplayName": "Limited", "ApiKeySha256": "{{ApiKeyAuthenticator.Hash(MailgateFactory.KeyLimited)}}", "RatePerMinute": 2, "FromAddress": "no-reply@mail.example.test" },
                  { "Id": "from-file", "DisplayName": "From File", "ApiKeySha256": "{{ApiKeyAuthenticator.Hash("a-key-that-only-the-file-knows")}}", "RatePerMinute": 50, "FromAddress": "no-reply@from-file.test" }
                ]
              }
            }
            """;
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:ConfigFile"] = WriteConfig(json);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, "a-key-that-only-the-file-knows"));
        Assert.Equal("from-file", factory.Queue.Messages.Single().SiteId);
    }

    [Fact]
    public async Task Settings_from_the_environment_or_secrets_override_the_file()
    {
        // The file gives site-a another key and name; settings added later (environment, secrets) win, entry by entry.
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:ConfigFile"] = WriteConfig(SiteJson("site-a", "the-key-from-the-file", "From File"));
        factory.LateSettings["Mailgate:Sites:0:ApiKeySha256"] = ApiKeyAuthenticator.Hash(MailgateFactory.KeyA);
        factory.LateSettings["Mailgate:Sites:0:DisplayName"] = "Site A";
        factory.LateSettings["Mailgate:Sites:0:FromAddress"] = MailgateFactory.SenderAddress;
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(client, MailgateFactory.KeyA));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(client, "the-key-from-the-file"));
        Assert.Equal("Site A", factory.Queue.Messages.Single().Email.FromName);
    }

    [Fact]
    public void A_file_that_was_asked_for_but_is_missing_stops_start_up_and_names_the_setting()
    {
        var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:ConfigFile"] = Path.Combine(_dir, "does-not-exist.json");

        using (factory)
        {
            var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

            Assert.Contains("Mailgate:ConfigFile", FullMessage(error));
        }
    }

    [Fact]
    public void A_file_with_broken_json_stops_start_up()
    {
        var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:ConfigFile"] = WriteConfig("{ not json");

        using (factory)
        {
            Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        }
    }

    [Fact]
    public void The_default_file_does_not_have_to_exist()
    {
        using var factory = new MailgateFactory();

        using var client = factory.CreateClient();

        Assert.NotNull(client); // no /config/mailgate.json on this machine, and that is fine
    }

    private static string FullMessage(Exception ex)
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
}
