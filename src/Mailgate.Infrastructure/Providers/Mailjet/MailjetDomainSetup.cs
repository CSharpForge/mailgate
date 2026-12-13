using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers.Mailjet;

/// <summary>
/// Mailjet's sender and DNS API (v3 REST) with the API key and secret key: a domain is the sender <c>*@domain</c> (mailjet.md MLJ-011,
/// MLJ-012).
/// </summary>
internal sealed class MailjetDomainSetup(HttpClient http, string apiKey, string secretKey) : HttpDomainSetup(http, "Mailjet", apiKey, secretKey)
{
    public override Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default) => Run(ct, () => ReadAsync(domain, ct));

    public override Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var answer = await SendAsync(HttpMethod.Post, "sender", new Dictionary<string, object> { ["Email"] = "*@" + domain, ["EmailType"] = "transactional" }, ct);
        if (!answer.Ok && !(answer.Status == 400 && Mentions(ErrorText(answer), "already")))
        {
            throw Refused(answer);
        }

        return await ReadAsync(domain, ct);
    });

    public override Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default) => Run(ct, async () =>
    {
        var sender = await FindSenderAsync(domain, ct);
        if (sender is null)
        {
            return DomainStatus.NotAdded;
        }

        if (await FindDnsAsync(domain, ct) is { } dns && JsonRead.Text(dns, "ID") is { } dnsId)
        {
            Check(await SendAsync(HttpMethod.Post, $"dns/{Path(dnsId)}/check", null, ct));
        }

        if (JsonRead.Text(sender.Value, "ID") is { } senderId)
        {
            Check(await SendAsync(HttpMethod.Post, $"sender/{Path(senderId)}/validate", null, ct));
        }

        return await ReadAsync(domain, ct);
    });

    protected override void Authorise(HttpRequestMessage request) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:{secretKey}")));

    protected override string? ErrorText(ApiAnswer answer) => JsonRead.Text(answer.Body, "ErrorMessage");

    /// <summary>A check that finds nothing yet is not an error; only a refused key ends the call.</summary>
    private void Check(ApiAnswer answer)
    {
        if (answer.Status is 401 or 403)
        {
            throw Refused(answer);
        }
    }

    private async Task<DomainStatus> ReadAsync(string domain, CancellationToken ct)
    {
        var sender = await FindSenderAsync(domain, ct);
        if (sender is null)
        {
            return DomainStatus.NotAdded;
        }

        var dns = await FindDnsAsync(domain, ct);
        if (dns is null)
        {
            return new DomainStatus(DomainState.Pending, [], "Mailjet has not published the domain's DNS records yet.");
        }

        var records = new List<RequiredRecord>();
        if (JsonRead.Text(dns.Value, "OwnerShipTokenRecordName") is { Length: > 0 } ownerName && JsonRead.Text(dns.Value, "OwnerShipToken") is { Length: > 0 } owner)
        {
            records.Add(Record("TXT", ownerName, owner, "Ownership"));
        }

        if (JsonRead.Text(dns.Value, "DKIMRecordName") is { Length: > 0 } dkimName && JsonRead.Text(dns.Value, "DKIMRecordValue") is { Length: > 0 } dkim)
        {
            records.Add(Record("TXT", dkimName, dkim, "DKIM"));
        }

        if (JsonRead.Text(dns.Value, "SPFRecordValue") is { Length: > 0 } spf)
        {
            records.Add(Record("TXT", "@", spf, "SPF"));
        }

        var verified = JsonRead.Text(sender.Value, "Status") == "Active" && JsonRead.Text(dns.Value, "DKIMStatus") == "OK";
        return new DomainStatus(verified ? DomainState.Verified : DomainState.Pending, records);
    }

    private async Task<JsonElement?> FindSenderAsync(string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, "sender?Email=" + Path("*@" + domain), null, ct);
        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        return JsonRead.Items(answer.Body, "Data")
            .Where(s => string.Equals(JsonRead.Text(s, "Email"), "*@" + domain, StringComparison.OrdinalIgnoreCase) && JsonRead.Text(s, "Status") != "Deleted")
            .Select(s => (JsonElement?)s)
            .FirstOrDefault();
    }

    private async Task<JsonElement?> FindDnsAsync(string domain, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, "dns?Limit=1000", null, ct);
        if (!answer.Ok)
        {
            throw Refused(answer);
        }

        return JsonRead.Items(answer.Body, "Data")
            .Where(d => string.Equals(JsonRead.Text(d, "Domain"), domain, StringComparison.OrdinalIgnoreCase))
            .Select(d => (JsonElement?)d)
            .FirstOrDefault();
    }
}
