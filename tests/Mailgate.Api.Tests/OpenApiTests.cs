using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Mailgate.Api.Tests;

public class OpenApiTests : IDisposable
{
    private readonly MailgateFactory _factory = new();
    private readonly HttpClient _client;

    public OpenApiTests()
    {
        _factory.ExtraSettings["Mailgate:OpenApi:Enabled"] = "true";
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> FetchAsync()
    {
        var response = await _client.GetAsync("/openapi/v1.json"); // no API key on purpose
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<JsonElement> DocAsync() => JsonDocument.Parse(await FetchAsync()).RootElement.Clone();

    private static JsonElement Op(JsonElement doc, string path, string method) => doc.GetProperty("paths").GetProperty(path).GetProperty(method);

    private static string[] Responses(JsonElement operation) => operation.GetProperty("responses").EnumerateObject().Select(p => p.Name).Order().ToArray();

    [Fact]
    public async Task It_is_served_as_json_openapi_3_without_an_api_key()
    {
        var response = await _client.GetAsync("/openapi/v1.json");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("json", response.Content.Headers.ContentType?.MediaType);
        var doc = await DocAsync();
        Assert.StartsWith("3.", doc.GetProperty("openapi").GetString());
        Assert.Equal("mailgate", doc.GetProperty("info").GetProperty("title").GetString());
    }

    [Fact]
    public async Task It_covers_exactly_the_two_site_endpoints_and_no_webhooks()
    {
        var doc = await DocAsync();

        var paths = doc.GetProperty("paths").EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["/v1/emails", "/v1/emails/{id}"], paths);
        Assert.Equal(["post"], doc.GetProperty("paths").GetProperty("/v1/emails").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(["get"], doc.GetProperty("paths").GetProperty("/v1/emails/{id}").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.DoesNotContain("webhook", (await FetchAsync()), StringComparison.OrdinalIgnoreCase);
        Assert.False(doc.TryGetProperty("servers", out _), "No server address is listed; each deployment has its own.");
    }

    [Fact]
    public async Task Sending_is_described_with_its_body_header_and_answers()
    {
        var doc = await DocAsync();
        var post = Op(doc, "/v1/emails", "post");

        Assert.Equal(["202", "400", "401", "413", "422", "429"], Responses(post));
        var header = post.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "Idempotency-Key");
        Assert.Equal("header", header.GetProperty("in").GetString());
        Assert.False(header.TryGetProperty("required", out var required) && required.GetBoolean());

        var body = post.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        var schema = Resolve(doc, body);
        var properties = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["attachments", "bcc", "cc", "htmlBody", "replyTo", "subject", "template", "textBody", "to", "values"], properties);

        // to, cc and bcc: one address or an array of addresses (OAS-003, API-017).
        foreach (var field in new[] { "to", "cc", "bcc" })
        {
            var list = Resolve(doc, NotNull(schema.GetProperty("properties").GetProperty(field)));
            var kinds = list.GetProperty("oneOf").EnumerateArray().Select(o => o.GetProperty("type").ToString()).Order().ToArray();
            Assert.Equal(["array", "string"], kinds);
        }

        var file = Resolve(doc, NotNull(Resolve(doc, NotNull(schema.GetProperty("properties").GetProperty("attachments"))).GetProperty("items")));
        Assert.Equal(["content", "contentType", "filename"], file.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray());

        var accepted = Resolve(doc, post.GetProperty("responses").GetProperty("202").GetProperty("content").GetProperty("application/json").GetProperty("schema"));
        Assert.True(accepted.GetProperty("properties").TryGetProperty("id", out _));
        Assert.True(accepted.GetProperty("properties").TryGetProperty("status", out _));

        var suppressed = Resolve(doc, post.GetProperty("responses").GetProperty("422").GetProperty("content").EnumerateObject().First().Value.GetProperty("schema"));
        Assert.True(suppressed.GetProperty("properties").TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task Reading_a_status_is_described_with_the_delivery_fields_and_its_answers()
    {
        var doc = await DocAsync();
        var get = Op(doc, "/v1/emails/{id}", "get");

        Assert.Equal(["200", "401", "404", "429"], Responses(get));
        var id = get.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "id");
        Assert.Equal("path", id.GetProperty("in").GetString());
        Assert.True(id.GetProperty("required").GetBoolean());

        var ok = Resolve(doc, get.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema"));
        var properties = ok.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Superset(new HashSet<string> { "id", "status", "attempts", "provider", "sentAt", "lastError", "delivery", "deliveryDetail", "deliveryUpdatedAt", "recipients" }, properties);
    }

    [Fact]
    public async Task The_api_key_header_is_declared_and_required_by_both_operations()
    {
        var doc = await DocAsync();

        var scheme = doc.GetProperty("components").GetProperty("securitySchemes").GetProperty("ApiKey");
        Assert.Equal("apiKey", scheme.GetProperty("type").GetString());
        Assert.Equal("header", scheme.GetProperty("in").GetString());
        Assert.Equal("X-Api-Key", scheme.GetProperty("name").GetString());
        foreach (var operation in new[] { Op(doc, "/v1/emails", "post"), Op(doc, "/v1/emails/{id}", "get") })
        {
            var requirement = Assert.Single(operation.GetProperty("security").EnumerateArray());
            Assert.True(requirement.TryGetProperty("ApiKey", out _));
        }
    }

    [Fact]
    public async Task Every_operation_has_a_stable_id_a_summary_and_a_description()
    {
        var doc = await DocAsync();

        Assert.Equal("sendEmail", Op(doc, "/v1/emails", "post").GetProperty("operationId").GetString());
        Assert.Equal("getEmailStatus", Op(doc, "/v1/emails/{id}", "get").GetProperty("operationId").GetString());
        foreach (var operation in new[] { Op(doc, "/v1/emails", "post"), Op(doc, "/v1/emails/{id}", "get") })
        {
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()));
        }
    }

    [Fact]
    public async Task It_is_valid_openapi_according_to_microsofts_reader()
    {
        var json = await FetchAsync();

        var (document, diagnostic) = OpenApiDocument.Parse(json, "json");

        Assert.NotNull(document);
        Assert.Empty(diagnostic?.Errors ?? []);
        Assert.Equal(2, document.Paths.Count);
    }

    [Fact]
    public async Task The_committed_copy_matches_what_the_application_serves()
    {
        var generated = JsonNode.Parse(await FetchAsync())!;
        var path = Path.Combine(FindRepositoryRoot(), "docs", "openapi", "mailgate.v1.json");

        if (Environment.GetEnvironmentVariable("UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, generated.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }

        Assert.True(File.Exists(path), "docs/openapi/mailgate.v1.json is missing. Create it with: UPDATE_OPENAPI=1 dotnet test tests/Mailgate.Api.Tests --filter OpenApiTests");
        var committed = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.True(
            JsonNode.DeepEquals(generated, committed),
            "The API description changed. Update the committed copy with: UPDATE_OPENAPI=1 dotnet test tests/Mailgate.Api.Tests --filter OpenApiTests");
    }

    /// <summary>Follows a "$ref" like "#/components/schemas/X" to the schema it names.</summary>
    /// <summary>A nullable property is <c>oneOf [null, schema]</c>; this returns the schema.</summary>
    private static JsonElement NotNull(JsonElement property) =>
        property.TryGetProperty("oneOf", out var options) && options.EnumerateArray().Any(o => o.TryGetProperty("type", out var t) && t.ToString() == "null")
            ? options.EnumerateArray().First(o => !(o.TryGetProperty("type", out var t) && t.ToString() == "null"))
            : property;

    private static JsonElement Resolve(JsonElement doc, JsonElement schema)
    {
        if (!schema.TryGetProperty("$ref", out var reference))
        {
            return schema;
        }

        var element = doc;
        foreach (var part in reference.GetString()!.TrimStart('#', '/').Split('/'))
        {
            element = element.GetProperty(part);
        }

        return element;
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mailgate.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Mailgate.slnx not found above the test output.");
    }
}
