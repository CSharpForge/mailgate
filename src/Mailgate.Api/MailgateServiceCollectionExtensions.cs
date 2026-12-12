using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Core.Access;
using Mailgate.Core.Delivery;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Delivery;
using Mailgate.Core.Suppression;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Brevo;
using Mailgate.Infrastructure.Providers.ElasticEmail;
using Mailgate.Infrastructure.Sites;
using Mailgate.Infrastructure.Suppression;
using Mailgate.Infrastructure.Providers.MailerSend;
using Mailgate.Infrastructure.Providers.Mailgun;
using Mailgate.Infrastructure.Providers.Mailjet;
using Mailgate.Infrastructure.Providers.Mailtrap;
using Mailgate.Infrastructure.Providers.Resend;
using Mailgate.Infrastructure.Providers.Smtp2go;
using Mailgate.Infrastructure.Queue;
using Mailgate.Infrastructure.Rotation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Mailgate.Api;

public static class MailgateServiceCollectionExtensions
{
    public static IServiceCollection AddMailgate(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MailgateOptions>(configuration.GetSection("Mailgate"));

        // Read and checked right away: a bad network entry must stop start-up before anything is served.
        var access = AccessPolicy.FromConfiguration(configuration);
        services.AddSingleton(access);
        if (access.TrustedProxies.Networks.Count > 0)
        {
            AccessControlSetup.ConfigureForwardedHeaders(services, access);
        }

        services.AddSingleton(TimeProvider.System);

        services.AddDbContextFactory<MailgateDbContext>((sp, options) =>
            options.UseSqlServer(sp.GetRequiredService<IConfiguration>().GetConnectionString("Default")));

        services.AddSingleton(sp => new SqlMessageStore(
            sp.GetRequiredService<IDbContextFactory<MailgateDbContext>>(),
            TimeSpan.FromMinutes(Options(sp).Worker.LeaseTimeoutMinutes)));
        services.AddSingleton<IMessageEnqueuer>(sp => sp.GetRequiredService<SqlMessageStore>());
        services.AddSingleton<IMessageWorkQueue>(sp => sp.GetRequiredService<SqlMessageStore>());
        services.AddSingleton<IMessageReader>(sp => sp.GetRequiredService<SqlMessageStore>());
        services.AddSingleton<IMessageRetention, SqlMessageRetention>();
        services.AddSingleton<IUsageStore, SqlUsageStore>();
        services.AddSingleton<IDeliveryStore, SqlDeliveryStore>();
        services.AddSingleton<SqlSuppressionList>();
        services.AddSingleton<ISuppressionList>(sp => sp.GetRequiredService<SqlSuppressionList>());
        services.AddSingleton<ISuppressionStore>(sp => sp.GetRequiredService<SqlSuppressionList>());
        services.AddSingleton<Mailgate.Core.Admin.IMessageLog, Mailgate.Infrastructure.Admin.SqlMessageLog>();
        services.AddSingleton(sp => new Mailgate.Core.Admin.ProviderOverview(
            Options(sp).Rotation.Providers.Select(p => new ProviderDefinition(p.Name, new QuotaPolicy(p.Limit, p.Window))).ToList(),
            sp.GetRequiredService<IUsageStore>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IReadinessCheck, SqlReadinessCheck>();
        services.AddSingleton<Mailgate.Core.Admin.IAuditLog, Mailgate.Infrastructure.Audit.SqlAuditLog>();

        services.AddSingleton<IProviderSelector>(sp => new ProviderSelector(
            Options(sp).Rotation.Providers.Select(p => new ProviderDefinition(p.Name, new QuotaPolicy(p.Limit, p.Window))).ToList(),
            sp.GetRequiredService<IUsageStore>(),
            sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton(sp =>
        {
            var retry = Options(sp).Retry;
            return new RetryPolicy(TimeSpan.FromSeconds(retry.BaseDelaySeconds), TimeSpan.FromSeconds(retry.MaxDelaySeconds), retry.MaxAttempts);
        });

        services.AddSingleton<IMessageDispatcher>(sp => new MessageDispatcher(
            sp.GetRequiredService<IMessageWorkQueue>(),
            sp.GetRequiredService<IProviderSelector>(),
            sp.GetServices<IEmailProvider>(),
            sp.GetRequiredService<RetryPolicy>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ISuppressionList>()));

        // Sites live in the database; Mailgate:Sites only seeds an empty one (see SitesStartup).
        services.AddSingleton<ISiteStore, SqlSiteStore>();
        services.AddSingleton<SiteDirectory>();

        services.AddSingleton(sp => new EmailSubmissionService(
            sp.GetRequiredService<IMessageEnqueuer>(),
            sp.GetRequiredService<IMessageReader>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ISuppressionList>()));

        AddProviderAdapters(services, configuration);
        AddWebhookReceivers(services, configuration);
        services.AddSingleton<DeliveryEventProcessor>();

        // Order matters: checks first, then migrations, then the worker.
        services.AddHostedService<StartupChecks>();
        services.AddHostedService<MigrationService>();
        services.AddHostedService<SitesStartup>();
        services.AddHostedService<DispatchHostedService>();
        services.AddHostedService<RetentionHostedService>();

        return services;
    }

    /// <summary>Registers the adapter for each real provider named in the rotation list. Providers not listed need no credentials.</summary>
    private static void AddProviderAdapters(IServiceCollection services, IConfiguration configuration)
    {
        var rotation = configuration.GetSection("Mailgate:Rotation:Providers").Get<List<ProviderOptions>>() ?? [];

        bool Listed(string name) => rotation.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        if (Listed(BrevoProvider.ProviderName))
        {
            AddAdapter<BrevoProvider, BrevoOptions>(services, "https://api.brevo.com/v3/", sp =>
            {
                var o = Options(sp);
                return new BrevoOptions { ApiKey = o.Brevo.ApiKey, SenderAddress = o.Sender.Address };
            });
        }

        if (Listed(MailjetProvider.ProviderName))
        {
            AddAdapter<MailjetProvider, MailjetOptions>(services, "https://api.mailjet.com/v3.1/", sp =>
            {
                var o = Options(sp);
                return new MailjetOptions { ApiKey = o.Mailjet.ApiKey, SecretKey = o.Mailjet.SecretKey, SenderAddress = o.Sender.Address };
            });
        }

        if (Listed(MailtrapProvider.ProviderName))
        {
            AddAdapter<MailtrapProvider, MailtrapOptions>(services, "https://send.api.mailtrap.io/api/", sp =>
            {
                var o = Options(sp);
                return new MailtrapOptions { ApiToken = o.Mailtrap.ApiToken, SenderAddress = o.Sender.Address };
            });
        }

        if (Listed(ResendProvider.ProviderName))
        {
            AddAdapter<ResendProvider, ResendOptions>(services, "https://api.resend.com/", sp =>
            {
                var o = Options(sp);
                return new ResendOptions { ApiKey = o.Resend.ApiKey, SenderAddress = o.Sender.Address };
            });
        }

        if (Listed(Smtp2goProvider.ProviderName))
        {
            AddAdapter<Smtp2goProvider, Smtp2goOptions>(services, "https://api.smtp2go.com/v3/", sp =>
            {
                var o = Options(sp);
                return new Smtp2goOptions { ApiKey = o.Smtp2go.ApiKey, SenderAddress = o.Sender.Address };
            });
        }

        if (Listed(MailgunProvider.ProviderName))
        {
            // Checked now: an unknown region must stop the start, naming the setting.
            var baseAddress = MailgunOptions.BaseAddressFor(configuration["Mailgate:Mailgun:Region"]);
            AddAdapter<MailgunProvider, MailgunOptions>(services, baseAddress.ToString(), sp =>
            {
                var o = Options(sp);
                return new MailgunOptions { ApiKey = o.Mailgun.ApiKey, Domain = o.Mailgun.Domain, SenderAddress = o.Sender.Address };
            });
        }

        // No webhook receiver: Elastic Email's free plan has no webhooks (docs/specs/elasticemail.md).
        if (Listed(ElasticEmailProvider.ProviderName))
        {
            AddAdapter<ElasticEmailProvider, ElasticEmailOptions>(services, "https://api.elasticemail.com/v4/", sp =>
            {
                var o = Options(sp);
                return new ElasticEmailOptions { ApiKey = o.ElasticEmail.ApiKey, SenderAddress = o.Sender.Address };
            });
        }

        if (Listed(MailerSendProvider.ProviderName))
        {
            AddAdapter<MailerSendProvider, MailerSendOptions>(services, "https://api.mailersend.com/v1/", sp =>
            {
                var o = Options(sp);
                return new MailerSendOptions { ApiToken = o.MailerSend.ApiToken, SenderAddress = o.Sender.Address };
            });
        }
    }

    /// <summary>
    /// A webhook receiver exists for each provider that is in the rotation list AND has a webhook secret. Without a secret there is
    /// no safe way to accept its calls, so that provider simply has no webhook endpoint (startup warns).
    /// </summary>
    private static void AddWebhookReceivers(IServiceCollection services, IConfiguration configuration)
    {
        var rotation = configuration.GetSection("Mailgate:Rotation:Providers").Get<List<ProviderOptions>>() ?? [];

        void Add(string provider, string settingPath, Func<MailgateOptions, string> secret, Func<string, IWebhookReceiver> create)
        {
            var listed = rotation.Any(p => string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase));
            if (listed && !string.IsNullOrWhiteSpace(configuration[settingPath]))
            {
                services.AddSingleton(sp => create(secret(Options(sp))));
            }
        }

        Add(BrevoProvider.ProviderName, "Mailgate:Webhooks:Brevo:Secret", o => o.Webhooks.Brevo.Secret, s => new BrevoWebhookReceiver(s));
        Add(MailjetProvider.ProviderName, "Mailgate:Webhooks:Mailjet:Secret", o => o.Webhooks.Mailjet.Secret, s => new MailjetWebhookReceiver(s));
        Add(MailtrapProvider.ProviderName, "Mailgate:Webhooks:Mailtrap:SigningSecret", o => o.Webhooks.Mailtrap.SigningSecret, s => new MailtrapWebhookReceiver(s));
        Add(ResendProvider.ProviderName, "Mailgate:Webhooks:Resend:SigningSecret", o => o.Webhooks.Resend.SigningSecret, s => new ResendWebhookReceiver(s));
        Add(Smtp2goProvider.ProviderName, "Mailgate:Webhooks:Smtp2go:Secret", o => o.Webhooks.Smtp2go.Secret, s => new Smtp2goWebhookReceiver(s));
        Add(MailgunProvider.ProviderName, "Mailgate:Webhooks:Mailgun:SigningKey", o => o.Webhooks.Mailgun.SigningKey, s => new MailgunWebhookReceiver(s));
        Add(MailerSendProvider.ProviderName, "Mailgate:Webhooks:MailerSend:SigningSecret", o => o.Webhooks.MailerSend.SigningSecret, s => new MailerSendWebhookReceiver(s));
    }

    /// <summary>One HTTP adapter: its own HttpClient (fixed HTTPS base address, 30 s timeout, rotating connections) and options.</summary>
    private static void AddAdapter<TProvider, TOptions>(IServiceCollection services, string baseAddress, Func<IServiceProvider, TOptions> options)
        where TProvider : class, IEmailProvider
        where TOptions : class
    {
        services.AddSingleton(options);
        services.AddHttpClient<TProvider>(client =>
            {
                client.BaseAddress = new Uri(baseAddress);
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        services.AddSingleton<IEmailProvider>(sp => sp.GetRequiredService<TProvider>());
    }

    private static MailgateOptions Options(IServiceProvider sp) => sp.GetRequiredService<IOptions<MailgateOptions>>().Value;
}
