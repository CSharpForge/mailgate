using System.Net.Http.Headers;
using System.Text;
using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.AhaSend;
using Mailgate.Infrastructure.Providers.Brevo;
using Mailgate.Infrastructure.Providers.Emailit;
using Mailgate.Infrastructure.Providers.Maileroo;
using Mailgate.Infrastructure.Providers.Mailjet;
using Mailgate.Infrastructure.Providers.Resend;
using Mailgate.Infrastructure.Providers.SendPulse;
using Mailgate.Infrastructure.Providers.ZeptoMail;

namespace Mailgate.Infrastructure.Providers;

/// <summary>
/// Describes one real provider for the admin page and builds its sender and webhook receiver from stored values
/// (docs/specs/provider-setup.md). Each sender gets its own HttpClient (made by <paramref name="http"/>, which the host backs with
/// IHttpClientFactory) with the provider's fixed HTTPS base address and a 30-second timeout.
/// </summary>
public abstract class HttpProviderAdapter(Func<HttpClient> http) : IProviderAdapter
{
    protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public abstract string Name { get; }

    public abstract string DisplayName { get; }

    public abstract IReadOnlyList<ProviderField> Fields { get; }

    public abstract QuotaPolicy SuggestedQuota { get; }

    public virtual bool HasWebhooks => true;

    public abstract string? WebhookSecretHint { get; }

    public abstract IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values);

    public abstract IWebhookReceiver CreateReceiver(string secret);

    /// <summary>True when this adapter sets up sending domains through the provider's API (domains.md).</summary>
    public virtual bool CanSetUpDomains => false;

    /// <summary>The domain setup; null when the adapter has none or its key is not stored.</summary>
    public virtual IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) => null;

    /// <summary>Checks the keys with read-only requests (PRV-021); by default there is no check.</summary>
    public virtual Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default) => Task.FromResult(KeyCheck.Unsupported);

    protected HttpClient Client(Uri baseAddress)
    {
        var client = http();
        client.BaseAddress = baseAddress;
        client.Timeout = Timeout;
        return client;
    }

    protected static string Value(IReadOnlyDictionary<string, string> values, string key) => values.GetValueOrDefault(key) ?? string.Empty;

    protected static ProviderField Secret(string key, string label, string? hint = null) => new(key, label, Secret: true, hint);

    /// <summary>An optional secret field (PRV-020), such as the key a provider's API needs to manage domains.</summary>
    protected static ProviderField OptionalSecret(string key, string label, string? hint = null) => new(key, label, Secret: true, hint, Optional: true);

    /// <summary>A stored value, or null when it is empty or not stored.</summary>
    protected static string? Stored(IReadOnlyDictionary<string, string> values, string key) =>
        values.GetValueOrDefault(key) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    public const string DomainKeyField = "DomainKey";
}

public sealed class BrevoAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.brevo.com/v3/");

    public override string Name => BrevoProvider.ProviderName;

    public override string DisplayName => "Brevo";

    public override IReadOnlyList<ProviderField> Fields { get; } = [Secret("ApiKey", "API key", "Brevo: SMTP & API, API keys.")];

    public override QuotaPolicy SuggestedQuota { get; } = new(300, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "Make one up (openssl rand -hex 32) and send it as the header X-Webhook-Token on the Brevo webhook.";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new BrevoProvider(Client(BaseAddress), new BrevoOptions { ApiKey = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) => new BrevoWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, "ApiKey") is { } key ? new BrevoDomainSetup(Client(BaseAddress), key) : null;

    /// <summary>BRV-015: GET /v3/account.</summary>
    public override Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default) =>
        KeyChecks.GetAsync(Client(BaseAddress), "Brevo", "account", r => r.Headers.Add("api-key", Value(values, "ApiKey")),
            (status, body) => status == 401 || (status == 400 && KeyChecks.Text(body, "code") == "unauthorized") ? KeyChecks.Refused("ApiKey", "Brevo", status) : null, ct);
}

public sealed class MailjetAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.mailjet.com/v3.1/");

    public override string Name => MailjetProvider.ProviderName;

    public override string DisplayName => "Mailjet";

    public override IReadOnlyList<ProviderField> Fields { get; } =
        [Secret("ApiKey", "API key"), Secret("SecretKey", "Secret key")];

    public override QuotaPolicy SuggestedQuota { get; } = new(200, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "Make one up and put it in the callback URL as the Basic password: https://mailgate:<secret>@<host>/webhooks/mailjet.";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new MailjetProvider(Client(BaseAddress), new MailjetOptions
        {
            ApiKey = Value(values, "ApiKey"), SecretKey = Value(values, "SecretKey"),
        });

    public override IWebhookReceiver CreateReceiver(string secret) => new MailjetWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, "ApiKey") is { } key && Stored(values, "SecretKey") is { } secret
            ? new MailjetDomainSetup(Client(new Uri("https://api.mailjet.com/v3/REST/")), key, secret)
            : null;

    /// <summary>MLJ-013: GET /v3/REST/sender?Limit=1 with Basic authentication.</summary>
    public override Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default) =>
        KeyChecks.GetAsync(Client(new Uri("https://api.mailjet.com/v3/REST/")), "Mailjet", "sender?Limit=1",
            r => r.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Value(values, "ApiKey")}:{Value(values, "SecretKey")}"))),
            (status, _) => status == 401 ? KeyChecks.Refused("ApiKey", "Mailjet", status) : null, ct);
}

public sealed class ResendAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.resend.com/");

    public override string Name => ResendProvider.ProviderName;

    public override string DisplayName => "Resend";

    public override IReadOnlyList<ProviderField> Fields { get; } =
    [
        Secret("ApiKey", "API key", "Resend: API Keys, with Sending access."),
        OptionalSecret(DomainKeyField, "Domain setup key", "For the Domains page: a Resend API key with Full access."),
    ];

    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "The webhook's signing secret from Resend (starts with whsec_).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new ResendProvider(Client(BaseAddress), new ResendOptions { ApiKey = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) => new ResendWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, DomainKeyField) is { } key ? new ResendDomainSetup(Client(BaseAddress), key) : null;

    /// <summary>RSD-015: GET /domains?limit=1; a sending-only key answers restricted_api_key, which proves it is real.</summary>
    public override async Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        Task<KeyCheck> Check(string field, string key, bool sendingOnlyIsFine) =>
            KeyChecks.GetAsync(Client(BaseAddress), "Resend", "domains?limit=1", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key),
                (status, body) =>
                {
                    var restricted = status == 401 && KeyChecks.Text(body, "name") == "restricted_api_key";
                    if (restricted)
                    {
                        return sendingOnlyIsFine ? KeyCheck.Works : KeyCheck.Refused(field, "This Resend key can only send. The domain setup key needs Full access.");
                    }

                    return status is 400 or 401 ? KeyChecks.Refused(field, "Resend", status) : null;
                },
                ct);

        var sending = await Check("ApiKey", Value(values, "ApiKey"), sendingOnlyIsFine: true);
        return Stored(values, DomainKeyField) is { } domainKey ? KeyCheck.Combine(sending, await Check(DomainKeyField, domainKey, sendingOnlyIsFine: false)) : sending;
    }
}

/// <summary>Free plan: 1,000 a month, 3 domains, signed webhooks (docs/specs/ahasend.md).</summary>
public sealed class AhaSendAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.ahasend.com/");

    public override string Name => AhaSendProvider.ProviderName;

    public override string DisplayName => "AhaSend";

    public override IReadOnlyList<ProviderField> Fields { get; } =
    [
        new("AccountId", "Account ID", Secret: false, "AhaSend: Account settings."),
        Secret("ApiKey", "API key", "AhaSend: Credentials, API Key v2, allowed to send for your domains."),
        OptionalSecret(DomainKeyField, "Domain setup key", "For the Domains page: an AhaSend API key with the domains:read and domains:write scopes."),
    ];

    public override QuotaPolicy SuggestedQuota { get; } = new(1000, QuotaWindow.Monthly);

    public override string? WebhookSecretHint => "The webhook's secret shown in AhaSend (starts with aha-whsec-).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new AhaSendProvider(Client(BaseAddress), new AhaSendOptions { AccountId = Value(values, "AccountId"), ApiKey = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) => new AhaSendWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, "AccountId") is { } account && Stored(values, DomainKeyField) is { } key
            ? new AhaSendDomainSetup(Client(BaseAddress), account.Trim(), key)
            : null;

    /// <summary>AHS-015: GET /v2/ping (any scope) with the API key; GET /v2/accounts/{account}/domains?limit=1 with the domain setup key.</summary>
    public override async Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        Task<KeyCheck> Check(string field, string key, string path, string what) =>
            KeyChecks.GetAsync(Client(BaseAddress), "AhaSend", path, r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key),
                (status, _) => status switch
                {
                    401 => KeyChecks.Refused(field, "AhaSend", status),
                    403 => KeyChecks.NotAllowed(field, "AhaSend", status, what),
                    _ => null,
                },
                ct);

        var sending = await Check("ApiKey", Value(values, "ApiKey"), "v2/ping", "be used");
        return Stored(values, DomainKeyField) is { } domainKey
            ? KeyCheck.Combine(sending, await Check(DomainKeyField, domainKey, $"v2/accounts/{Uri.EscapeDataString(Value(values, "AccountId").Trim())}/domains?limit=1", "read domains (domains:read)"))
            : sending;
    }
}

/// <summary>Free plan: 3,000 a month, 2 domains, signed webhooks (docs/specs/maileroo.md).</summary>
public sealed class MailerooAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://smtp.maileroo.com/api/v2/");

    public override string Name => MailerooProvider.ProviderName;

    public override string DisplayName => "Maileroo";

    public override IReadOnlyList<ProviderField> Fields { get; } =
    [
        Secret("ApiKey", "Sending key", "Maileroo: Domains, Sending Keys."),
        OptionalSecret(DomainKeyField, "Domain setup key", "For the Domains page: a Maileroo account API key (roo_) with the domains scopes."),
    ];

    public override QuotaPolicy SuggestedQuota { get; } = new(3000, QuotaWindow.Monthly);

    public override string? WebhookSecretHint => "The webhook's shared secret shown in Maileroo.";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new MailerooProvider(Client(BaseAddress), new MailerooOptions { ApiKey = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) => new MailerooWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, DomainKeyField) is { } key ? new MailerooDomainSetup(Client(new Uri("https://api.maileroo.com/v1/")), key) : null;

    /// <summary>MLR-014: only the domain setup key can be checked (GET /v1/domains?page=1); the sending key has no read-only request.</summary>
    public override async Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        if (Stored(values, DomainKeyField) is not { } key)
        {
            return KeyCheck.Unsupported;
        }

        var domain = await KeyChecks.GetAsync(Client(new Uri("https://api.maileroo.com/v1/")), "Maileroo", "domains?page=1",
            r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key),
            (status, _) => status switch
            {
                401 => KeyChecks.Refused(DomainKeyField, "Maileroo", status),
                403 => KeyChecks.NotAllowed(DomainKeyField, "Maileroo", status, "read domains (domains.read)"),
                _ => null,
            },
            ct);
        return KeyCheck.Combine(domain, KeyCheck.Unsupported);
    }
}

/// <summary>Free SMTP plan: 12,000 a month, 50 an hour, 2 domains, no webhooks (docs/specs/sendpulse.md).</summary>
public sealed class SendPulseAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.sendpulse.com/");

    public override string Name => SendPulseProvider.ProviderName;

    public override string DisplayName => "SendPulse";

    public override IReadOnlyList<ProviderField> Fields { get; } = [Secret("ApiKey", "API key", "SendPulse: SMTP, Generate API key.")];

    /// <summary>SPL-012: counted by the hour (ROT-020); the 12,000 a month is found by SendPulse's quota answer (SPL-005).</summary>
    public override QuotaPolicy SuggestedQuota { get; } = new(50, QuotaWindow.Hourly);

    /// <summary>SendPulse documents no webhooks for its SMTP service.</summary>
    public override bool HasWebhooks => false;

    public override string? WebhookSecretHint => null;

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new SendPulseProvider(Client(BaseAddress), new SendPulseOptions { ApiKey = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) =>
        throw new NotSupportedException("SendPulse has no webhooks.");

    /// <summary>SPL-013: GET /smtp/senders with the API key; 401 and 403 refuse it.</summary>
    public override Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default) =>
        KeyChecks.GetAsync(Client(BaseAddress), "SendPulse", "smtp/senders",
            r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(values, "ApiKey")),
            (status, _) => status is 401 or 403 ? KeyChecks.Refused("ApiKey", "SendPulse", status) : null,
            ct);
}

/// <summary>Free tier: 3,000 a month, 100 a day, 3 domains, signed webhooks (docs/specs/emailit.md).</summary>
public sealed class EmailitAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.emailit.com/");

    public override string Name => EmailitProvider.ProviderName;

    public override string DisplayName => "Emailit";

    public override IReadOnlyList<ProviderField> Fields { get; } =
    [
        Secret("ApiKey", "API key", "Emailit: API Keys; the Sending scope is enough."),
        OptionalSecret(DomainKeyField, "Domain setup key", "For the Domains page: an Emailit API key with Full Access."),
    ];

    /// <summary>EIT-011: the 100 a day is the limit that matters; the monthly credits are found by Emailit's 402 answer (EIT-004).</summary>
    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "The webhook's secret from Emailit (starts with whsec_).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new EmailitProvider(Client(BaseAddress), new EmailitOptions { ApiKey = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) => new EmailitWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, DomainKeyField) is { } key ? new EmailitDomainSetup(Client(BaseAddress), key) : null;

    /// <summary>EIT-014: GET /v2/domains?limit=1; a Sending-scope key answers 403, which proves it is real.</summary>
    public override async Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        Task<KeyCheck> Check(string field, string key, bool sendingOnlyIsFine) =>
            KeyChecks.GetAsync(Client(BaseAddress), "Emailit", "v2/domains?limit=1", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key),
                (status, _) => status switch
                {
                    401 => KeyChecks.Refused(field, "Emailit", status),
                    403 => sendingOnlyIsFine ? KeyCheck.Works : KeyCheck.Refused(field, "This Emailit key may only send (HTTP 403). The domain setup key needs Full Access."),
                    _ => null,
                },
                ct);

        var sending = await Check("ApiKey", Value(values, "ApiKey"), sendingOnlyIsFine: true);
        return Stored(values, DomainKeyField) is { } domainKey ? KeyCheck.Combine(sending, await Check(DomainKeyField, domainKey, sendingOnlyIsFine: false)) : sending;
    }
}

/// <summary>
/// One-time free credit: 10,000 emails for 6 months, 100 a day until Zoho reviews the account, up to 100 domains; webhooks with a
/// shared secret; no domain API (docs/specs/zeptomail.md).
/// </summary>
public sealed class ZeptoMailAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    public const string DataCenterField = "DataCenter";

    /// <summary>ZPM-011: Zoho's data centers and their API hosts; the first is the default.</summary>
    private static readonly IReadOnlyList<(string Code, Uri Host)> DataCenters =
    [
        ("us", new Uri("https://cpaas.zoho.com/")),
        ("eu", new Uri("https://cpaas.zoho.eu/")),
        ("in", new Uri("https://cpaas.zoho.in/")),
        ("au", new Uri("https://cpaas.zoho.com.au/")),
        ("jp", new Uri("https://cpaas.zoho.jp/")),
        ("ca", new Uri("https://cpaas.zohocloud.ca/")),
        ("uk", new Uri("https://cpaas.zoho.uk/")),
        ("ae", new Uri("https://cpaas.zoho.ae/")),
        ("sg", new Uri("https://cpaas.zoho.sg/")),
        ("sa", new Uri("https://cpaas.zoho.sa/")),
    ];

    public override string Name => ZeptoMailProvider.ProviderName;

    public override string DisplayName => "ZeptoMail";

    public override IReadOnlyList<ProviderField> Fields { get; } =
    [
        new(DataCenterField, "Data center", Secret: false, "Where your Zoho account lives: us (zoho.com), eu, in, au, jp, ca, uk, ae, sg or sa.", [.. DataCenters.Select(d => d.Code)]),
        Secret("ApiKey", "Send Mail token", "ZeptoMail: Mail Agents, your agent, SMTP/API, Send Mail token."),
    ];

    /// <summary>ZPM-010: the 100 a day before review; the one-time 10,000 credit is found by ZeptoMail's answers (ZPM-004).</summary>
    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "Make one up (openssl rand -hex 32) and add it to the ZeptoMail webhook as an authorization header named X-Webhook-Token.";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new ZeptoMailProvider(Client(Host(Value(values, DataCenterField))), new ZeptoMailOptions { Token = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) => new ZeptoMailWebhookReceiver(secret);

    private static Uri Host(string dataCenter)
    {
        var code = dataCenter.Trim();
        if (code.Length == 0)
        {
            return DataCenters[0].Host;
        }

        foreach (var (known, host) in DataCenters)
        {
            if (string.Equals(known, code, StringComparison.OrdinalIgnoreCase))
            {
                return host;
            }
        }

        throw new ArgumentException("The ZeptoMail data center is not one of: " + string.Join(", ", DataCenters.Select(d => d.Code)) + ".", nameof(dataCenter));
    }
}

/// <summary>Every real adapter, for registration.</summary>
public static class ProviderAdapters
{
    public static IReadOnlyList<IProviderAdapter> All(Func<HttpClient> http) =>
    [
        new BrevoAdapter(http),
        new MailjetAdapter(http),
        new ResendAdapter(http),
        new AhaSendAdapter(http),
        new MailerooAdapter(http),
        new SendPulseAdapter(http),
        new EmailitAdapter(http),
        new ZeptoMailAdapter(http),
    ];
}
