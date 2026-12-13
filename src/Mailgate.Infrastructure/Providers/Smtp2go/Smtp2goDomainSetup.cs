using System.Text.Json;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.Smtp2go;

/// <summary>SMTP2GO's sender domain API with the API key, which must be allowed the /domain/* endpoints (smtp2go.md SGO-014, SGO-015).</summary>
internal sealed class Smtp2goDomainSetup(HttpClient http, string apiKey) : HttpDomainSetup(http, "SMTP2GO", apiKey)
{
    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, () => CallAsync("domain/view", domain, ct));

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, "domain/add", new Dictionary<string, object> { ["domain"] = domain, ["auto_verify"] = true }, ct);
        if (answer.Ok)
        {
            var added = Parse(answer, domain);
            return added.State == DomainState.NotAdded ? await CallAsync("domain/view", domain, ct) : added;
        }

        if (Mentions(ErrorText(answer), "already"))
        {
            return await CallAsync("domain/view", domain, ct);
        }

        throw Refused(answer);
    });

    public override Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Run(ct, () => CallAsync("domain/verify", domain, ct));

    protected override void Authorise(HttpRequestMessage request) => request.Headers.Add("X-Smtp2go-Api-Key", apiKey);

    protected override string? ErrorText(ApiAnswer answer) =>
        JsonRead.Text(JsonRead.Get(answer.Body, "data") ?? answer.Body, "error") ?? JsonRead.Text(answer.Body, "error");

    private async Task<DomainStatus> CallAsync(string path, string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Post, path, new Dictionary<string, object> { ["domain"] = domain }, ct);
        if (!answer.Ok)
        {
            // SGO-015: a key without permission for the endpoint is a refused key.
            var code = JsonRead.Text(JsonRead.Get(answer.Body, "data") ?? answer.Body, "error_code");
            if (code is not null && code.Contains("ENDPOINT_PERMISSION_DENIED", StringComparison.Ordinal))
            {
                throw new DomainSetupFailure($"{Label} refused the key, or the key may not manage domains (HTTP {answer.Status}).");
            }

            if (path == "domain/verify" && Mentions(ErrorText(answer), "not found", "does not exist"))
            {
                return DomainStatus.NotAdded;
            }

            throw Refused(answer);
        }

        return Parse(answer, domain);
    }

    private static DomainStatus Parse(ApiAnswer answer, string domain)
    {
        var entry = JsonRead.Items(JsonRead.Path(answer.Body, "data") ?? answer.Body, "domains")
            .Select(d => JsonRead.Get(d, "domain"))
            .FirstOrDefault(d => d is { } value && string.Equals(JsonRead.Text(value, "fulldomain"), domain, StringComparison.OrdinalIgnoreCase));
        if (entry is not { } d)
        {
            return DomainStatus.NotAdded;
        }

        var records = new List<RequiredRecord>();
        if (JsonRead.Text(d, "dkim_selector") is { Length: > 0 } dkimSelector && JsonRead.Text(d, "dkim_value") is { Length: > 0 } dkim)
        {
            records.Add(Record("CNAME", $"{dkimSelector}._domainkey.{domain}", dkim, "DKIM"));
        }

        if (JsonRead.Text(d, "rpath_selector") is { Length: > 0 } rpathSelector && JsonRead.Text(d, "rpath_value") is { Length: > 0 } rpath)
        {
            records.Add(Record("CNAME", $"{rpathSelector}.{domain}", rpath, "Return path"));
        }

        if (records.Count == 0)
        {
            throw new JsonException("No DKIM or return-path record.");
        }

        var verified = JsonRead.Flag(d, "dkim_verified") && JsonRead.Flag(d, "rpath_verified");
        return new DomainStatus(verified ? DomainState.Verified : DomainState.Pending, records);
    }
}
