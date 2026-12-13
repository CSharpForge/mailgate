using System.Net.Http.Headers;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.Maileroo;

/// <summary>Maileroo's Account API (v1) with an account API key (maileroo.md MLR-012, MLR-013).</summary>
internal sealed class MailerooDomainSetup(HttpClient http, string accountKey) : HttpDomainSetup(http, "Maileroo", accountKey)
{
    private const int MaxPages = 10;

    /// <summary>The records Maileroo needs for sending; its MX (inbound mail) and tracking records are left out (MLR-012).</summary>
    private static readonly (string Key, string Purpose)[] RecordKeys = [("dkim_record", "DKIM"), ("spf_record", "SPF"), ("dmarc_record", "DMARC")];

    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
        await FindAsync(domain, ct) is { } id ? await ReadAsync(id, ct) : DomainStatus.NotAdded);

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, "domains", new Dictionary<string, object> { ["type"] = "custom", ["domain_name"] = domain }, ct);
        if (answer.Ok && JsonRead.Path(answer.Body, "data") is { } data && JsonRead.Text(data, "id") is { Length: > 0 } id)
        {
            return await ReadAsync(id, ct);
        }

        if (!answer.Ok && !Mentions(ErrorText(answer), "already", "exists"))
        {
            throw Refused(answer);
        }

        return await FindAsync(domain, ct) is { } existing ? await ReadAsync(existing, ct) : DomainStatus.NotAdded;
    });

    public override Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        if (await FindAsync(domain, ct) is not { } id)
        {
            return DomainStatus.NotAdded;
        }

        var answer = await SendAsync(HttpMethod.Post, $"domains/{Path(id)}/scan-dns", null, ct);
        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        return await ReadAsync(id, ct);
    });

    protected override void Authorise(HttpRequestMessage request) => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accountKey);

    protected override string? ErrorText(ApiAnswer answer) => JsonRead.Path(answer.Body, "error") is { } error ? JsonRead.Text(error, "message") : null;

    private async Task<string?> FindAsync(string domain, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var answer = await SendAsync(HttpMethod.Get, $"domains?page={page}", null, ct);
            if (!answer.Ok)
            {
                throw Refused(answer);
            }

            var data = JsonRead.Path(answer.Body, "data") ?? answer.Body;
            var id = JsonRead.Items(data, "domains")
                .Where(d => string.Equals(JsonRead.Text(d, "domain_name"), domain, StringComparison.OrdinalIgnoreCase))
                .Select(d => JsonRead.Text(d, "id"))
                .FirstOrDefault(i => !string.IsNullOrEmpty(i));
            if (id is not null || page >= (JsonRead.Number(data, "total_pages") ?? 1))
            {
                return id;
            }
        }

        return null;
    }

    private async Task<DomainStatus> ReadAsync(string id, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, $"domains/{Path(id)}", null, ct);
        if (answer.Status == 404)
        {
            return DomainStatus.NotAdded;
        }

        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        var data = JsonRead.Path(answer.Body, "data") ?? answer.Body;
        var dns = JsonRead.Get(data, "dns_records");
        var records = new List<RequiredRecord>();
        foreach (var (key, purpose) in RecordKeys)
        {
            if (dns is { } all && JsonRead.Get(all, key) is { } entry
                && JsonRead.Text(entry, "host") is { Length: > 0 } host
                && JsonRead.Text(entry, "record") is { Length: > 0 } value)
            {
                records.Add(Record("TXT", host, value, purpose));
            }
        }

        return new DomainStatus(JsonRead.Flag(data, "status") ? DomainState.Verified : DomainState.Pending, records);
    }
}
