using System.Net.Http.Headers;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.Resend;

/// <summary>Resend's domains API with a full-access key (resend.md RSD-013, RSD-014).</summary>
internal sealed class ResendDomainSetup(HttpClient http, string key) : HttpDomainSetup(http, "Resend", key)
{
    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
        await FindAsync(domain, ct) is { } id ? await ReadAsync(id, ct) : DomainStatus.NotAdded);

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, "domains", new Dictionary<string, object> { ["name"] = domain }, ct);
        if (answer.Ok && JsonRead.Text(answer.Body, "id") is { Length: > 0 } id)
        {
            return await ReadAsync(id, ct);
        }

        if (!answer.Ok && !Mentions(ErrorText(answer), "already", "registered"))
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

        var answer = await SendAsync(HttpMethod.Post, $"domains/{Path(id)}/verify", null, ct);
        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        return await ReadAsync(id, ct);
    });

    protected override void Authorise(HttpRequestMessage request) => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

    protected override string? ErrorText(ApiAnswer answer) => JsonRead.Text(answer.Body, "message");

    private async Task<string?> FindAsync(string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, "domains?limit=100", null, ct);
        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        return JsonRead.Items(answer.Body, "data")
            .Where(d => string.Equals(JsonRead.Text(d, "name"), domain, StringComparison.OrdinalIgnoreCase))
            .Select(d => JsonRead.Text(d, "id"))
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));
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

        var records = JsonRead.Items(answer.Body, "records")
            .Where(r => !string.Equals(JsonRead.Text(r, "record"), "Tracking", StringComparison.OrdinalIgnoreCase))
            .Where(r => JsonRead.Text(r, "type") is { Length: > 0 } && JsonRead.Text(r, "value") is { Length: > 0 })
            .Select(r => Record(JsonRead.Text(r, "type")!, JsonRead.Text(r, "name") ?? "@", JsonRead.Text(r, "value")!, JsonRead.Text(r, "record") ?? "DNS", JsonRead.Number(r, "priority")))
            .ToList();

        var status = JsonRead.Text(answer.Body, "status");
        return status == "verified"
            ? new DomainStatus(DomainState.Verified, records)
            : new DomainStatus(DomainState.Pending, records, status is "failed" or "temporary_failure" ? $"Resend has not found the records yet ({status})." : null);
    }
}
