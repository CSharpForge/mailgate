using System.Net.Http.Headers;
using System.Text.Json;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Dns;

/// <summary>
/// Public DNS through Cloudflare's DNS-over-HTTPS JSON API (domains.md DOM-018): one GET per lookup, no account or key. The JSON format has no
/// RFC, so anything unexpected is a failed lookup, never a guess.
/// </summary>
public sealed class CloudflareDohResolver(Func<HttpClient> http) : IPublicDns
{
    public static readonly Uri Endpoint = new("https://cloudflare-dns.com/dns-query");
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const int NoError = 0;
    private const int NameError = 3;

    private static readonly Dictionary<string, int> Types = new(StringComparer.Ordinal)
    {
        ["TXT"] = 16,
        ["CNAME"] = 5,
        ["MX"] = 15,
    };

    public async Task<DnsLookup> LookupAsync(string name, string type, CancellationToken ct = default)
    {
        if (!Types.TryGetValue(type, out var code))
        {
            throw new ArgumentException("Only TXT, CNAME and MX can be looked up.", nameof(type));
        }

        var uri = new Uri($"{Endpoint}?name={Uri.EscapeDataString(name)}&type={type}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await http().SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return DnsLookup.Fail($"Cloudflare DNS answered HTTP {(int)response.StatusCode}");
            }

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
            return Read(json.RootElement, code, type);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return ex switch
            {
                OperationCanceledException => DnsLookup.Fail("Cloudflare DNS did not answer in time"),
                JsonException => DnsLookup.Fail("Cloudflare DNS gave an answer that could not be read"),
                _ => DnsLookup.Fail("Cloudflare DNS could not be reached: " + ex.GetType().Name),
            };
        }
    }

    private static DnsLookup Read(JsonElement root, int code, string type)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Status", out var status) || !status.TryGetInt32(out var rcode))
        {
            return DnsLookup.Fail("Cloudflare DNS gave an answer without a status");
        }

        if (rcode == NameError)
        {
            return DnsLookup.Missing;
        }

        if (rcode != NoError)
        {
            return DnsLookup.Fail($"Cloudflare DNS answered with DNS status {rcode}");
        }

        var values = new List<string>();
        if (root.TryGetProperty("Answer", out var answers))
        {
            if (answers.ValueKind != JsonValueKind.Array)
            {
                return DnsLookup.Fail("Cloudflare DNS gave an answer that could not be read");
            }

            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.ValueKind == JsonValueKind.Object
                    && answer.TryGetProperty("type", out var kind) && kind.TryGetInt32(out var answerType) && answerType == code
                    && answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
                {
                    values.Add(Value(type, data.GetString()!));
                }
            }
        }

        return values.Count == 0 ? DnsLookup.None : new DnsLookup(DnsLookupStatus.Found, values);
    }

    private static string Value(string type, string data) => type switch
    {
        "TXT" => DnsNames.TxtValue(data),
        "MX" => DnsNames.Target(data.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [_, var target] ? target : data),
        _ => DnsNames.Target(data),
    };
}
