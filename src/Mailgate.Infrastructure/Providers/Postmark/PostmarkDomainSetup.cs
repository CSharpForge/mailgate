using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.Postmark;

/// <summary>Postmark's Domains API with the account API token (postmark.md PMK-012, PMK-013).</summary>
internal sealed class PostmarkDomainSetup(HttpClient http, string accountToken) : HttpDomainSetup(http, "Postmark", accountToken)
{
    /// <summary>Postmark's error code for a domain that exists already.</summary>
    private const int AlreadyExists = 512;

    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
        await FindAsync(domain, ct) is { } id ? await ReadAsync(id, ct) : DomainStatus.NotAdded);

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(
            HttpMethod.Post, "domains", new Dictionary<string, object> { ["Name"] = domain, ["ReturnPathDomain"] = "pm-bounces." + domain }, ct);
        if (answer.Ok && JsonRead.Text(answer.Body, "ID") is { Length: > 0 })
        {
            return Parse(answer);
        }

        if (answer.Ok || JsonRead.Number(answer.Body, "ErrorCode") != AlreadyExists)
        {
            throw Refused(answer);
        }

        return await FindAsync(domain, ct) is { } id ? await ReadAsync(id, ct) : DomainStatus.NotAdded;
    });

    public override Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        if (await FindAsync(domain, ct) is not { } id)
        {
            return DomainStatus.NotAdded;
        }

        foreach (var check in new[] { "verifyDkim", "verifyReturnPath" })
        {
            var answer = await SendAsync(HttpMethod.Put, $"domains/{Path(id)}/{check}", null, ct);
            if (!answer.Ok)
            {
                throw Refused(answer);
            }
        }

        return await ReadAsync(id, ct);
    });

    protected override void Authorise(HttpRequestMessage request) => request.Headers.Add("X-Postmark-Account-Token", accountToken);

    protected override string? ErrorText(ApiAnswer answer) =>
        JsonRead.Number(answer.Body, "ErrorCode") is { } code ? $"ErrorCode {code} {JsonRead.Text(answer.Body, "Message")}".Trim() : JsonRead.Text(answer.Body, "Message");

    private async Task<string?> FindAsync(string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, "domains?count=500&offset=0", null, ct);
        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        return JsonRead.Items(answer.Body, "Domains")
            .Where(d => string.Equals(JsonRead.Text(d, "Name"), domain, StringComparison.OrdinalIgnoreCase))
            .Select(d => JsonRead.Text(d, "ID"))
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

        return Parse(answer);
    }

    private DomainStatus Parse(ApiAnswer answer)
    {
        var body = answer.Body;
        var records = new List<RequiredRecord>();
        var pendingHost = JsonRead.Text(body, "DKIMPendingHost");
        var (dkimHost, dkimValue) = !string.IsNullOrEmpty(pendingHost)
            ? (pendingHost, JsonRead.Text(body, "DKIMPendingTextValue"))
            : (JsonRead.Text(body, "DKIMHost"), JsonRead.Text(body, "DKIMTextValue"));
        if (!string.IsNullOrEmpty(dkimHost) && !string.IsNullOrEmpty(dkimValue))
        {
            records.Add(Record("TXT", dkimHost, dkimValue, "DKIM"));
        }

        if (JsonRead.Text(body, "ReturnPathDomain") is { Length: > 0 } returnPath && JsonRead.Text(body, "ReturnPathDomainCNAMEValue") is { Length: > 0 } target)
        {
            records.Add(Record("CNAME", returnPath, target, "Return path"));
        }

        var verified = JsonRead.Flag(body, "DKIMVerified") && JsonRead.Flag(body, "ReturnPathDomainVerified");
        return new DomainStatus(verified ? DomainState.Verified : DomainState.Pending, records);
    }
}
