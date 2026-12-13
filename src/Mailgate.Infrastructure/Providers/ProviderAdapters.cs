using Mailgate.Core.Domains;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.AhaSend;
using Mailgate.Infrastructure.Providers.Brevo;
using Mailgate.Infrastructure.Providers.ElasticEmail;
using Mailgate.Infrastructure.Providers.Maileroo;
using Mailgate.Infrastructure.Providers.Mailjet;
using Mailgate.Infrastructure.Providers.Postmark;
using Mailgate.Infrastructure.Providers.Resend;
using Mailgate.Infrastructure.Providers.Smtp;
using Mailgate.Infrastructure.Providers.Smtp2go;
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

    public abstract IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress);

    public abstract IWebhookReceiver CreateReceiver(string secret);

    /// <summary>True when this adapter sets up sending domains through the provider's API (domains.md).</summary>
    public virtual bool CanSetUpDomains => false;

    /// <summary>The domain setup; null when the adapter has none or its key is not stored.</summary>
    public virtual IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) => null;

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

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new BrevoProvider(Client(BaseAddress), new BrevoOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new BrevoWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, "ApiKey") is { } key ? new BrevoDomainSetup(Client(BaseAddress), key) : null;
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

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new MailjetProvider(Client(BaseAddress), new MailjetOptions
        {
            ApiKey = Value(values, "ApiKey"), SecretKey = Value(values, "SecretKey"), SenderAddress = senderAddress,
        });

    public override IWebhookReceiver CreateReceiver(string secret) => new MailjetWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, "ApiKey") is { } key && Stored(values, "SecretKey") is { } secret
            ? new MailjetDomainSetup(Client(new Uri("https://api.mailjet.com/v3/REST/")), key, secret)
            : null;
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

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new ResendProvider(Client(BaseAddress), new ResendOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new ResendWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, DomainKeyField) is { } key ? new ResendDomainSetup(Client(BaseAddress), key) : null;
}

public sealed class Smtp2goAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.smtp2go.com/v3/");

    public override string Name => Smtp2goProvider.ProviderName;

    public override string DisplayName => "SMTP2GO";

    public override IReadOnlyList<ProviderField> Fields { get; } =
        [Secret("ApiKey", "API key", "SMTP2GO: Sending, API Keys. For the Domains page, allow it the Domains endpoints too.")];

    public override QuotaPolicy SuggestedQuota { get; } = new(1000, QuotaWindow.Monthly);

    public override string? WebhookSecretHint => "Make one up and put \"Bearer <secret>\" in the webhook's Authorization header field (JSON output).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new Smtp2goProvider(Client(BaseAddress), new Smtp2goOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new Smtp2goWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, "ApiKey") is { } key ? new Smtp2goDomainSetup(Client(BaseAddress), key) : null;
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

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new SweegoProvider(Client(BaseAddress), new SweegoOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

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

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new AhaSendProvider(Client(BaseAddress), new AhaSendOptions { AccountId = Value(values, "AccountId"), ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new AhaSendWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, "AccountId") is { } account && Stored(values, DomainKeyField) is { } key
            ? new AhaSendDomainSetup(Client(BaseAddress), account.Trim(), key)
            : null;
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

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new MailerooProvider(Client(BaseAddress), new MailerooOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new MailerooWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, DomainKeyField) is { } key ? new MailerooDomainSetup(Client(new Uri("https://api.maileroo.com/v1/")), key) : null;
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

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new PostmarkProvider(Client(BaseAddress), new PostmarkOptions { ServerToken = Value(values, "ServerToken"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new PostmarkWebhookReceiver(secret);

    public override bool CanSetUpDomains => true;

    public override IDomainSetup? CreateDomainSetup(IReadOnlyDictionary<string, string> values) =>
        Stored(values, DomainKeyField) is { } key ? new PostmarkDomainSetup(Client(BaseAddress), key) : null;
}

/// <summary>No webhooks: Elastic Email's free plan has none (docs/specs/elasticemail.md).</summary>
public sealed class ElasticEmailAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.elasticemail.com/v4/");

    public override string Name => ElasticEmailProvider.ProviderName;

    public override string DisplayName => "Elastic Email";

    public override IReadOnlyList<ProviderField> Fields { get; } = [Secret("ApiKey", "API key", "With the SendHttp access level.")];

    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Daily);

    public override bool HasWebhooks => false;

    public override string? WebhookSecretHint => null;

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new ElasticEmailProvider(Client(BaseAddress), new ElasticEmailOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) =>
        throw new ArgumentException("Elastic Email has no webhooks on its free plan.", nameof(secret));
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

    public IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress)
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
            SenderAddress = senderAddress,
        });
    }

    public IWebhookReceiver CreateReceiver(string secret) =>
        throw new ArgumentException("SMTP gives no delivery reports, so it has no webhooks.", nameof(secret));
}

/// <summary>Every real adapter, for registration.</summary>
public static class ProviderAdapters
{
    public static IReadOnlyList<IProviderAdapter> All(Func<HttpClient> http) =>
    [
        new BrevoAdapter(http),
        new MailjetAdapter(http),
        new ResendAdapter(http),
        new Smtp2goAdapter(http),
        new ElasticEmailAdapter(http),
        new SweegoAdapter(http),
        new AhaSendAdapter(http),
        new MailerooAdapter(http),
        new PostmarkAdapter(http),
        new SmtpAdapter(),
    ];
}
