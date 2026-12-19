using System.Net.Http.Headers;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.Emailit;

/// <summary>Emailit's domains API (v2) with a Full Access key (emailit.md EIT-012, EIT-013).</summary>
internal sealed class EmailitDomainSetup(HttpClient http, string key) : HttpDomainSetup(http, "Emailit", key)
{
    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, () => ReadAsync(domain, ct));

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, "v2/domains", new Dictionary<string, object> { ["name"] = domain }, ct);
        if (answer.Ok)
        {
            return Parse(answer);
        }

        return answer.Status == 409 || Mentions(ErrorText(answer), "already", "exists", "taken")
            ? await ReadAsync(domain, ct)
            : throw Refused(answer);
    });

    public override Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, $"v2/domains/{Path(domain)}/verify", null, ct);
        if (answer.Status == 404)
        {
            return DomainStatus.NotAdded;
        }

        return answer.Ok ? Parse(answer) : throw Refused(answer);
    });

    protected override void Authorise(HttpRequestMessage request) => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

    protected override string? ErrorText(ApiAnswer answer) => JsonRead.Text(answer.Body, "message") ?? JsonRead.Text(answer.Body, "error");

    private async Task<DomainStatus> ReadAsync(string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, $"v2/domains/{Path(domain)}", null, ct);
        if (answer.Status == 404)
        {
            return DomainStatus.NotAdded;
        }

        return answer.Ok ? Parse(answer) : throw Refused(answer);
    }

    private DomainStatus Parse(ApiAnswer answer)
    {
        // The domain object, also when an answer wraps it in "data".
        var domain = JsonRead.Get(answer.Body, "data") is { ValueKind: System.Text.Json.JsonValueKind.Object } data ? data : answer.Body;

        var records = JsonRead.Items(domain, "dns_records")
            .Where(r => JsonRead.Flag(r, "required"))
            .Where(r => JsonRead.Text(r, "type") is { Length: > 0 } && JsonRead.Text(r, "name") is { Length: > 0 } && JsonRead.Text(r, "value") is { Length: > 0 })
            .Select(r =>
            {
                var type = JsonRead.Text(r, "type")!;
                var name = JsonRead.Text(r, "name")!;
                var value = JsonRead.Text(r, "value")!;
                return Record(type, name, value, Purpose(type, name, value), JsonRead.Number(r, "priority"));
            })
            .ToList();

        return JsonRead.Text(domain, "verification_status") switch
        {
            "verified" => new DomainStatus(DomainState.Verified, records),
            "denied" => DomainStatus.Failed("Emailit denied this domain" + (Clean(JsonRead.Text(domain, "denial_reason")) is { Length: > 0 } reason ? ": " + reason : ".")),
            "pending_review" => new DomainStatus(DomainState.Pending, records, "Emailit is reviewing this domain."),
            _ => new DomainStatus(DomainState.Pending, records),
        };
    }

    private static string Purpose(string type, string name, string value) =>
        name.Contains("._domainkey.", StringComparison.OrdinalIgnoreCase) ? "DKIM"
        : string.Equals(type, "MX", StringComparison.OrdinalIgnoreCase) ? "Return path"
        : value.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase) ? "SPF"
        : "DNS";
}
