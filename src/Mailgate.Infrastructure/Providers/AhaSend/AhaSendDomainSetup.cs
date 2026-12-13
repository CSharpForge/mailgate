using System.Net.Http.Headers;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.AhaSend;

/// <summary>AhaSend's domains API (v2) with a key that has the domains:read and domains:write scopes (ahasend.md AHS-013, AHS-014).</summary>
internal sealed class AhaSendDomainSetup(HttpClient http, string accountId, string key) : HttpDomainSetup(http, "AhaSend", key)
{
    private string Domains => $"v2/accounts/{Path(accountId)}/domains";

    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, () => ReadAsync(domain, ct));

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, Domains, new Dictionary<string, object> { ["domain"] = domain }, ct);
        if (answer.Ok)
        {
            return Parse(answer);
        }

        return answer.Status == 409 ? await ReadAsync(domain, ct) : throw Refused(answer);
    });

    public override Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, $"{Domains}/{Path(domain)}/check-dns", null, ct);
        if (answer.Status == 404)
        {
            return DomainStatus.NotAdded;
        }

        return answer.Ok ? Parse(answer) : throw Refused(answer);
    });

    protected override void Authorise(HttpRequestMessage request) => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

    protected override string? ErrorText(ApiAnswer answer) => JsonRead.Text(answer.Body, "message");

    private async Task<DomainStatus> ReadAsync(string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, $"{Domains}/{Path(domain)}", null, ct);
        if (answer.Status == 404)
        {
            return DomainStatus.NotAdded;
        }

        return answer.Ok ? Parse(answer) : throw Refused(answer);
    }

    private static DomainStatus Parse(ApiAnswer answer)
    {
        var records = JsonRead.Items(answer.Body, "dns_records")
            .Where(r => JsonRead.Flag(r, "required"))
            .Where(r => JsonRead.Text(r, "type") is { Length: > 0 } && JsonRead.Text(r, "host") is { Length: > 0 } && JsonRead.Text(r, "content") is { Length: > 0 })
            .Select(r => Record(JsonRead.Text(r, "type")!, JsonRead.Text(r, "host")!, JsonRead.Text(r, "content")!, JsonRead.Text(r, "label") ?? "DNS"))
            .ToList();

        return new DomainStatus(JsonRead.Flag(answer.Body, "dns_valid") ? DomainState.Verified : DomainState.Pending, records);
    }
}
