using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Brevo;
using Mailgate.Infrastructure.Providers.ElasticEmail;
using Mailgate.Infrastructure.Providers.MailerSend;
using Mailgate.Infrastructure.Providers.Mailgun;
using Mailgate.Infrastructure.Providers.Mailjet;
using Mailgate.Infrastructure.Providers.Mailtrap;
using Mailgate.Infrastructure.Providers.Resend;
using Mailgate.Infrastructure.Providers.Smtp;
using Mailgate.Infrastructure.Providers.Smtp2go;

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

    protected HttpClient Client(Uri baseAddress)
    {
        var client = http();
        client.BaseAddress = baseAddress;
        client.Timeout = Timeout;
        return client;
    }

    protected static string Value(IReadOnlyDictionary<string, string> values, string key) => values.GetValueOrDefault(key) ?? string.Empty;

    protected static ProviderField Secret(string key, string label, string? hint = null) => new(key, label, Secret: true, hint);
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
}

public sealed class MailtrapAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://send.api.mailtrap.io/api/");

    public override string Name => MailtrapProvider.ProviderName;

    public override string DisplayName => "Mailtrap";

    public override IReadOnlyList<ProviderField> Fields { get; } = [Secret("ApiToken", "API token")];

    public override QuotaPolicy SuggestedQuota { get; } = new(150, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "The signing secret Mailtrap shows for the webhook.";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new MailtrapProvider(Client(BaseAddress), new MailtrapOptions { ApiToken = Value(values, "ApiToken"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new MailtrapWebhookReceiver(secret);
}

public sealed class ResendAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.resend.com/");

    public override string Name => ResendProvider.ProviderName;

    public override string DisplayName => "Resend";

    public override IReadOnlyList<ProviderField> Fields { get; } = [Secret("ApiKey", "API key")];

    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "The webhook's signing secret from Resend (starts with whsec_).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new ResendProvider(Client(BaseAddress), new ResendOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new ResendWebhookReceiver(secret);
}

public sealed class Smtp2goAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.smtp2go.com/v3/");

    public override string Name => Smtp2goProvider.ProviderName;

    public override string DisplayName => "SMTP2GO";

    public override IReadOnlyList<ProviderField> Fields { get; } = [Secret("ApiKey", "API key")];

    public override QuotaPolicy SuggestedQuota { get; } = new(1000, QuotaWindow.Monthly);

    public override string? WebhookSecretHint => "Make one up and put \"Bearer <secret>\" in the webhook's Authorization header field (JSON output).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new Smtp2goProvider(Client(BaseAddress), new Smtp2goOptions { ApiKey = Value(values, "ApiKey"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new Smtp2goWebhookReceiver(secret);
}

public sealed class MailgunAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    public override string Name => MailgunProvider.ProviderName;

    public override string DisplayName => "Mailgun";

    public override IReadOnlyList<ProviderField> Fields { get; } =
    [
        Secret("ApiKey", "API key"),
        new("Domain", "Sending domain", Secret: false, "The domain as added in Mailgun, for example mail.example.com."),
        new("Region", "Region", Secret: false, "Where the domain was created.", ["US", "EU"]),
    ];

    public override QuotaPolicy SuggestedQuota { get; } = new(100, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "The HTTP webhook signing key (Settings, API Security). It is not the API key.";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new MailgunProvider(
            Client(MailgunOptions.BaseAddressFor(Value(values, "Region"))),
            new MailgunOptions { ApiKey = Value(values, "ApiKey"), Domain = Value(values, "Domain"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new MailgunWebhookReceiver(secret);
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

public sealed class MailerSendAdapter(Func<HttpClient> http) : HttpProviderAdapter(http)
{
    private static readonly Uri BaseAddress = new("https://api.mailersend.com/v1/");

    public override string Name => MailerSendProvider.ProviderName;

    public override string DisplayName => "MailerSend";

    public override IReadOnlyList<ProviderField> Fields { get; } = [Secret("ApiToken", "API token")];

    /// <summary>500 messages a month, but only 100 API requests a day: 16 a day keeps within both.</summary>
    public override QuotaPolicy SuggestedQuota { get; } = new(16, QuotaWindow.Daily);

    public override string? WebhookSecretHint => "The webhook's signing secret (webhook version 2).";

    public override IEmailProvider CreateSender(IReadOnlyDictionary<string, string> values, string senderAddress) =>
        new MailerSendProvider(Client(BaseAddress), new MailerSendOptions { ApiToken = Value(values, "ApiToken"), SenderAddress = senderAddress });

    public override IWebhookReceiver CreateReceiver(string secret) => new MailerSendWebhookReceiver(secret);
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
        new MailtrapAdapter(http),
        new ResendAdapter(http),
        new Smtp2goAdapter(http),
        new MailgunAdapter(http),
        new ElasticEmailAdapter(http),
        new MailerSendAdapter(http),
        new SmtpAdapter(),
    ];
}
