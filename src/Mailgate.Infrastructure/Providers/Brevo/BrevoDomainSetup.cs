using System.Text.Json;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.Brevo;

/// <summary>Brevo's sender domains API with the account's API key (brevo.md BRV-013, BRV-014).</summary>
internal sealed class BrevoDomainSetup(HttpClient http, string apiKey) : HttpDomainSetup(http, "Brevo", apiKey)
{
    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, () => ReadAsync(domain, ct));

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, "senders/domains", new Dictionary<string, object> { ["name"] = domain }, ct);
        if (!answer.Ok && !(answer.Status == 400 && Mentions(ErrorText(answer), "already exist")))
        {
            throw Refused(answer);
        }

        return await ReadAsync(domain, ct);
    });

    public override Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        // A 400 here means the records do not match yet: not an error, the read below shows the state.
        var answer = await SendAsync(HttpMethod.Put, $"senders/domains/{Path(domain)}/authenticate", null, ct);
        if (!answer.Ok && answer.Status is not (400 or 404))
        {
            throw Refused(answer);
        }

        return await ReadAsync(domain, ct);
    });

    protected override void Authorise(HttpRequestMessage request) => request.Headers.Add("api-key", apiKey);

    protected override string? ErrorText(ApiAnswer answer) =>
        string.Join(": ", new[] { JsonRead.Text(answer.Body, "code"), JsonRead.Text(answer.Body, "message") }.Where(t => !string.IsNullOrWhiteSpace(t)));

    private async Task<DomainStatus> ReadAsync(string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, $"senders/domains/{Path(domain)}", null, ct);
        if (answer.Status == 404)
        {
            return DomainStatus.NotAdded;
        }

        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        var dns = JsonRead.Get(answer.Body, "dns_records") ?? throw new JsonException("No dns_records.");
        // Every entry is read, not a fixed list: the live API asks for DKIM as two CNAMEs under keys
        // (dkim1Record, dkim2Record) that Brevo's reference does not document (BRV-013).
        var records = new List<RequiredRecord>();
        if (dns.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in dns.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object
                    && JsonRead.Text(property.Value, "type") is { Length: > 0 } type
                    && JsonRead.Text(property.Value, "value") is { Length: > 0 } value)
                {
                    var host = JsonRead.Text(property.Value, "host_name");
                    records.Add(Record(type, string.IsNullOrWhiteSpace(host) ? "@" : host, value, Purpose(property.Name)));
                }
            }
        }

        return new DomainStatus(JsonRead.Flag(answer.Body, "authenticated") ? DomainState.Verified : DomainState.Pending, records);
    }

    private static string Purpose(string key) =>
        key.Contains("dkim", StringComparison.OrdinalIgnoreCase) ? "DKIM"
        : key.Contains("dmarc", StringComparison.OrdinalIgnoreCase) ? "DMARC"
        : key.Contains("code", StringComparison.OrdinalIgnoreCase) ? "Ownership"
        : "DNS";
}
