using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Domains;
using Mailgate.Infrastructure.Providers;

namespace Mailgate.Infrastructure.Dns;

/// <summary>Builds a Cloudflare client per token, each with its own HttpClient from the host's factory.</summary>
public sealed class CloudflareZonesFactory(Func<HttpClient> http) : IDnsZonesFactory
{
    public static readonly Uri BaseAddress = new("https://api.cloudflare.com/client/v4/");

    public IDnsZones Create(string token)
    {
        var client = http();
        client.BaseAddress = BaseAddress;
        client.Timeout = TimeSpan.FromSeconds(30);
        return new CloudflareZones(client, token);
    }
}

/// <summary>
/// Cloudflare's DNS API (v4) for the Domains page (domains.md DOM-011, DOM-012, DOM-016): finds a domain's zone, lists records at a name,
/// adds records as DNS only with automatic TTL, and changes a record's content. It has no delete. Errors become
/// <see cref="DnsZoneException"/> with Cloudflare's message, never the token.
/// </summary>
public sealed class CloudflareZones(HttpClient http, string token) : IDnsZones
{
    public const int MaxTxtChunk = 255;
    public const int MaxComment = 100;

    public async Task<DnsZone?> FindZoneAsync(string domain, CancellationToken ct = default)
    {
        var name = domain.Trim().TrimEnd('.').ToLowerInvariant();
        while (name.Count(c => c == '.') >= 1)
        {
            var answer = await SendAsync(HttpMethod.Get, "zones?name=" + Uri.EscapeDataString(name), null, ct);
            var zone = Results(answer).FirstOrDefault();
            if (JsonRead.Text(zone, "id") is { Length: > 0 } id)
            {
                return new DnsZone(id, JsonRead.Text(zone, "name") ?? name);
            }

            name = name[(name.IndexOf('.') + 1)..];
        }

        return null;
    }

    public async Task<IReadOnlyList<ZoneRecord>> ListAsync(DnsZone zone, string name, CancellationToken ct = default)
    {
        var answer = await SendAsync(HttpMethod.Get, $"zones/{Uri.EscapeDataString(zone.Id)}/dns_records?name={Uri.EscapeDataString(name)}&per_page=100", null, ct);
        return Results(answer)
            .Where(r => JsonRead.Text(r, "id") is { Length: > 0 } && JsonRead.Text(r, "type") is { Length: > 0 })
            .Select(r => new ZoneRecord(JsonRead.Text(r, "id")!, JsonRead.Text(r, "type")!, JsonRead.Text(r, "name") ?? name, JsonRead.Text(r, "content") ?? string.Empty, JsonRead.Number(r, "priority")))
            .ToList();
    }

    public async Task AddAsync(DnsZone zone, DnsRecord record, string comment, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>
        {
            ["type"] = record.Type,
            ["name"] = record.Name,
            ["content"] = Content(record),
            ["ttl"] = 1,
            ["comment"] = comment.Length > MaxComment ? comment[..MaxComment] : comment,
        };
        if (record.Type == "CNAME")
        {
            body["proxied"] = false;
        }

        if (record.Priority is { } priority)
        {
            body["priority"] = priority;
        }

        Results(await SendAsync(HttpMethod.Post, $"zones/{Uri.EscapeDataString(zone.Id)}/dns_records", body, ct));
    }

    public async Task UpdateAsync(DnsZone zone, string recordId, DnsRecord record, CancellationToken ct = default) =>
        Results(await SendAsync(
            HttpMethod.Patch,
            $"zones/{Uri.EscapeDataString(zone.Id)}/dns_records/{Uri.EscapeDataString(recordId)}",
            new Dictionary<string, object> { ["content"] = Content(record) },
            ct));

    /// <summary>A TXT value quoted and split into quoted strings of at most 255 characters (DOM-011); other values as they are.</summary>
    public static string Content(DnsRecord record)
    {
        if (record.Type != "TXT")
        {
            return record.Value;
        }

        var parts = new List<string>();
        for (var i = 0; i < record.Value.Length || parts.Count == 0; i += MaxTxtChunk)
        {
            var chunk = record.Value.Substring(i, Math.Min(MaxTxtChunk, record.Value.Length - i));
            parts.Add("\"" + chunk.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"");
        }

        return string.Join(' ', parts);
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        try
        {
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonElement json;
            try
            {
                using var doc = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
                json = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new DnsZoneException($"Cloudflare gave an answer mailgate could not read (HTTP {(int)response.StatusCode}).");
            }

            var status = (int)response.StatusCode;
            if (status is 401 or 403)
            {
                throw new DnsZoneException($"Cloudflare refused the token, or it may not edit this zone's DNS (HTTP {status}).");
            }

            if (status is < 200 or >= 300 || !JsonRead.Flag(json, "success"))
            {
                throw new DnsZoneException(Describe(json, status));
            }

            return json;
        }
        catch (HttpRequestException)
        {
            throw new DnsZoneException("Could not reach Cloudflare (network error).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DnsZoneException("Cloudflare did not answer in time.");
        }
    }

    private static IEnumerable<JsonElement> Results(JsonElement answer) => JsonRead.Items(answer, "result");

    private string Describe(JsonElement json, int status)
    {
        var errors = JsonRead.Items(json, "errors")
            .Select(e => $"{JsonRead.Text(e, "message")} (code {JsonRead.Text(e, "code")})")
            .ToList();
        var text = errors.Count > 0 ? string.Join("; ", errors) : $"HTTP {status}";
        text = new string(text.Replace(token, "[removed]", StringComparison.Ordinal).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return text.Length > 200 ? text[..200] : text;
    }
}
