using System.Net.Http.Headers;
using System.Text;
using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.AhaSend;
using Mailgate.Infrastructure.Providers.Brevo;
using Mailgate.Infrastructure.Providers.Maileroo;
using Mailgate.Infrastructure.Providers.Mailjet;
using Mailgate.Infrastructure.Providers.Postmark;
using Mailgate.Infrastructure.Providers.Resend;
using Mailgate.Infrastructure.Providers.Smtp;
using Mailgate.Infrastructure.Providers.Sweego;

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

/// <summary>Free plan: 100 a day, any number of domains, one signed webhook (docs/specs/sweego.md).</summary>
public sealed class SweegoAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.sweego.io/");

    public override string Name => SweegoProvider.ProviderName;

    public override string DisplayName => "Sweego";

    public override IReadOnlyList<ProviderField> Fields { get; } =
        [Secret("ApiKey", "API key", "Sweego: Credentials, Create API key, with access to your sending domains.")];

    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "The webhook's secret shown in Sweego (64 characters).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new SweegoProvider(Client(BaseAddress), new SweegoOptions { ApiKey = Value(values, "ApiKey") });

    public override IWebhookReceiver CreateReceiver(string secret) => new SweegoWebhookReceiver(secret);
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

/// <summary>Free plan: 100 a month, up to 10 domains, webhooks with Basic authentication (docs/specs/postmark.md).</summary>
public sealed class PostmarkAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.postmarkapp.com/");

    public override string Name => PostmarkProvider.ProviderName;

    public override string DisplayName => "Postmark";

    public override IReadOnlyList<ProviderField> Fields { get; } =
    [
        Secret("ServerToken", "Server API token", "Postmark: your server, API Tokens."),
        OptionalSecret(DomainKeyField, "Domain setup key", "For the Domains page: the Account API token (Postmark: Account, API Tokens)."),
    ];

    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Monthly);

    public override string? WebhookSecretHint => "Make one up and put it in the webhook URL as the Basic password: https://mailgate:<secret>@<host>/webhooks/postmark.";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values) =>
        new PostmarkProvider(Client(BaseAddress), new PostmarkOptions { ServerToken = Value(values, "ServerToken") });

    public override IWebhookReceiver CreateReceiver(string secret) => new PostmarkWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, DomainKeyField) is { } key ? new PostmarkDomainSetup(Client(BaseAddress), key) : null;

    /// <summary>PMK-014: GET /server with the server token; GET /servers?count=1&amp;offset=0 with the account token.</summary>
    public override async Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        Task<KeyCheck> Check(string field, string header, string key, string path) =>
            KeyChecks.GetAsync(Client(BaseAddress), "Postmark", path, r => r.Headers.Add(header, key),
                (status, _) => status == 401 ? KeyChecks.Refused(field, "Postmark", status) : null, ct);

        var server = await Check("ServerToken", "X-Postmark-Server-Token", Value(values, "ServerToken"), "server");
        return Stored(values, DomainKeyField) is { } account
            ? KeyCheck.Combine(server, await Check(DomainKeyField, "X-Postmark-Account-Token", account, "servers?count=1&offset=0"))
            : server;
    }
}

/// <summary>
/// Any SMTP server with TLS: a mailbox at the domain's mail host, a company server or a relay (docs/specs/smtp.md). It sends over SMTP with MailKit rather than HTTP, so it has no use
/// for the HttpClient factory, and SMTP gives no delivery reports, so it has no webhooks.
/// </summary>
public sealed class SmtpAdapter(Func<ISmtpSession>? sessions = null) : IProviderAdapter
{
    public const string SslOnConnect = "SSL/TLS";
    public const string StartTls = "STARTTLS";

    private readonly Func<ISmtpSession> _sessions = sessions ?? (() => new MailKitSmtpSession());

    public string Name => SmtpProvider.ProviderName;

    public string DisplayName => "SMTP server";

    public IReadOnlyList<ProviderField> Fields { get; } =
    [
        new("Host", "Server", Secret: false, "The SMTP server's host name, as your mail host documents it, for example smtp.example.com."),
        new("Port", "Port", Secret: false, "Usually 465 with SSL/TLS, or 587 with STARTTLS."),
        new("Security", "Encryption", Secret: false, "Plain, unencrypted SMTP is not offered.", [SslOnConnect, StartTls]),
        new("UserName", "User name", Secret: false, "Usually the full mailbox address."),
        new("Password", "Password", Secret: true, "The password for that user name."),
    ];

    /// <summary>No limit: servers allow very different amounts, so mailgate sends until the server answers that its limit is reached (ROT-014).</summary>
    public QuotaPolicy SuggestedQuota { get; } = new(null, QuotaWindow.Daily);

    public bool HasWebhooks => false;

    public string? WebhookSecretHint => null;

    public IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values)
    {
        if (!int.TryParse(values.GetValueOrDefault("Port"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port))
        {
            throw new ArgumentException("The SMTP port must be a number from 1 to 65535 (usually 465 or 587).", nameof(values));
        }

        var security = values.GetValueOrDefault("Security") switch
        {
            SslOnConnect => SmtpSecurity.SslOnConnect,
            StartTls => SmtpSecurity.StartTls,
            _ => throw new ArgumentException("The SMTP security must be SSL/TLS or STARTTLS.", nameof(values)),
        };

        return new SmtpProvider(_sessions, new SmtpOptions
        {
            Host = values.GetValueOrDefault("Host") ?? string.Empty,
            Port = port,
            Security = security,
            UserName = values.GetValueOrDefault("UserName") ?? string.Empty,
            Password = values.GetValueOrDefault("Password") ?? string.Empty,
        });
    }

    public IWebhookReceiver CreateReceiver(string secret) =>
        throw new ArgumentException("SMTP gives no delivery reports, so it has no webhooks.", nameof(secret));

    /// <summary>SMT-013: sign in and disconnect, sending nothing.</summary>
    public async Task<KeyCheck> CheckKeysAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        try
        {
            return await ((SmtpProvider)CreateSender(values)).CheckSignInAsync(ct);
        }
        catch (ArgumentException)
        {
            return KeyCheck.Unreachable("The SMTP settings could not be read for a check.");
        }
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
        new SweegoAdapter(http),
        new AhaSendAdapter(http),
        new MailerooAdapter(http),
        new PostmarkAdapter(http),
        new SmtpAdapter(),
    ];
}
