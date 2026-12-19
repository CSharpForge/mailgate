using Mailgate.Core.Queue;
using Mailgate.Core.Providers;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Core.Access;
using Mailgate.Core.Delivery;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Delivery;
using Mailgate.Core.Suppression;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers;
using Mailgate.Infrastructure.Secrets;
using Mailgate.Infrastructure.Sites;
using Mailgate.Infrastructure.Suppression;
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
        services.AddSingleton<Mailgate.Core.Admin.IMessageRequeue, Mailgate.Infrastructure.Admin.SqlMessageRequeue>();
        services.AddSingleton(sp => new Mailgate.Core.Admin.MessageRequeueAdmin(
            sp.GetRequiredService<Mailgate.Core.Admin.IMessageRequeue>(),
            sp.GetRequiredService<Mailgate.Core.Admin.IAuditLog>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new Mailgate.Core.Admin.ProviderOverview(
            () => sp.GetRequiredService<ProviderRoster>().Current.Rotation,
            sp.GetRequiredService<IUsageStore>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IReadinessCheck, SqlReadinessCheck>();
        services.AddSingleton<Mailgate.Core.Admin.IAuditLog, Mailgate.Infrastructure.Audit.SqlAuditLog>();

        // Providers live in the database and are set up in the admin interface (docs/specs/provider-setup.md). The key that encrypts
        // their credentials is read and checked right away: a missing or malformed key stops the start, naming the setting (PRV-013).
        var secrets = new SecretBox(configuration[SecretBox.SettingName]);
        services.AddSingleton(secrets);
        services.AddSingleton<IProviderStore, SqlProviderStore>();
        AddProviderAdapters(services);
        // Failure alerts (docs/specs/alerts.md): channels are data, set up on the Alerts page; the hub queues, throttles and posts.
        services.AddSingleton<Mailgate.Core.Alerts.IAlertChannelStore, Mailgate.Infrastructure.Alerts.SqlAlertChannelStore>();
        services.AddSingleton<Mailgate.Core.Alerts.IAlertChannelType>(sp => new Mailgate.Infrastructure.Alerts.DiscordAlertChannelType(
            () => sp.GetRequiredService<IHttpClientFactory>().CreateClient(ProviderHttpClient),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton(sp => new Mailgate.Core.Alerts.AlertHub(
            sp.GetRequiredService<Mailgate.Core.Alerts.IAlertChannelStore>(),
            sp.GetServices<Mailgate.Core.Alerts.IAlertChannelType>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<Mailgate.Core.Alerts.IAlertSink>(sp => sp.GetRequiredService<Mailgate.Core.Alerts.AlertHub>());
        services.AddSingleton<Mailgate.Core.Alerts.AlertAdmin>();

        services.AddSingleton(sp => new ProviderRoster(sp.GetRequiredService<IProviderStore>(), sp.GetServices<IProviderAdapter>(), sp.GetRequiredService<Mailgate.Core.Alerts.IAlertSink>()));
        services.AddSingleton<IProviderSelector>(sp => new RosterProviderSelector(
            sp.GetRequiredService<ProviderRoster>(),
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
            sp.GetRequiredService<ProviderRoster>(),
            sp.GetRequiredService<RetryPolicy>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ISuppressionList>())
        {
            Alerts = sp.GetRequiredService<Mailgate.Core.Alerts.IAlertSink>(),
        });

        // Sending domains at the providers and in Cloudflare (docs/specs/domains.md). The Cloudflare token is stored encrypted like provider keys.
        services.AddSingleton<Mailgate.Core.Domains.IDnsSettings, Mailgate.Infrastructure.Dns.SqlDnsSettings>();
        services.AddSingleton<Mailgate.Core.Domains.IDnsZonesFactory>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            return new Mailgate.Infrastructure.Dns.CloudflareZonesFactory(() => factory.CreateClient(ProviderHttpClient));
        });
        services.AddSingleton(sp => new Mailgate.Core.Domains.DomainAdmin(
            sp.GetRequiredService<IProviderStore>(),
            sp.GetRequiredService<ProviderRoster>(),
            sp.GetServices<IProviderAdapter>(),
            sp.GetRequiredService<ISiteStore>(),
            sp.GetRequiredService<Mailgate.Core.Domains.IDnsSettings>(),
            sp.GetRequiredService<Mailgate.Core.Domains.IDnsZonesFactory>(),
            sp.GetRequiredService<Mailgate.Core.Admin.IAuditLog>(),
            sp.GetRequiredService<TimeProvider>()));

        // Templates (docs/specs/templates.md).
        services.AddSingleton<Mailgate.Core.Templates.ITemplateStore, Mailgate.Infrastructure.Templates.SqlTemplateStore>();
        services.AddSingleton<Mailgate.Core.Templates.TemplateAdmin>();

        // Domain health (DOM-018 to DOM-025): public DNS through Cloudflare's DNS-over-HTTPS JSON API, each domain's last result in the database.
        services.AddSingleton<Mailgate.Core.Domains.IPublicDns>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            return new Mailgate.Infrastructure.Dns.CloudflareDohResolver(() => factory.CreateClient(ProviderHttpClient));
        });
        services.AddSingleton<Mailgate.Core.Domains.IDomainHealthStore, Mailgate.Infrastructure.Dns.SqlDomainHealthStore>();
        services.AddSingleton(sp => new Mailgate.Core.Domains.DomainHealthCheck(
            sp.GetRequiredService<Mailgate.Core.Domains.DomainAdmin>(),
            sp.GetRequiredService<ProviderRoster>(),
            sp.GetRequiredService<Mailgate.Core.Domains.IPublicDns>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new Mailgate.Core.Domains.DomainHealthMonitor(
            sp.GetRequiredService<Mailgate.Core.Domains.DomainHealthCheck>(),
            sp.GetRequiredService<Mailgate.Core.Domains.IDomainHealthStore>(),
            sp.GetRequiredService<Mailgate.Core.Domains.DomainAdmin>(),
            sp.GetRequiredService<Mailgate.Core.Alerts.IAlertSink>(),
            sp.GetRequiredService<Mailgate.Core.Admin.IAuditLog>(),
            sp.GetRequiredService<TimeProvider>()));

        // One instance, so its one-test-per-provider-per-minute limit holds across requests (PRV-026).
        services.AddSingleton(sp => new ProviderTester(
            sp.GetRequiredService<ProviderRoster>(),
            sp.GetServices<IProviderAdapter>(),
            sp.GetRequiredService<ISiteStore>(),
            sp.GetRequiredService<ISuppressionList>(),
            sp.GetRequiredService<IMessageEnqueuer>(),
            sp.GetRequiredService<IProviderSelector>(),
            sp.GetRequiredService<Mailgate.Core.Admin.IAuditLog>(),
            sp.GetRequiredService<TimeProvider>()));

        // Sites live in the database; Mailgate:Sites only seeds an empty one (see SitesStartup).
        services.AddSingleton<ISiteStore, SqlSiteStore>();
        services.AddSingleton<SiteDirectory>();

        services.AddSingleton(sp => new EmailSubmissionService(
            sp.GetRequiredService<IMessageEnqueuer>(),
            sp.GetRequiredService<IMessageReader>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ISuppressionList>(),
            sp.GetRequiredService<Mailgate.Core.Templates.ITemplateStore>()));

        services.AddSingleton<DeliveryEventProcessor>();

        // Order matters: checks first, then migrations, then the worker.
        services.AddHostedService<StartupChecks>();
        services.AddHostedService<MigrationService>();
        services.AddHostedService<AlertsStartup>();
        services.AddHostedService<ProvidersStartup>();
        services.AddHostedService<SitesStartup>();
        services.AddHostedService<DispatchHostedService>();
        services.AddHostedService<RetentionHostedService>();
        services.AddHostedService<DomainHealthHostedService>();
        services.AddHostedService<AlertsHostedService>();

        return services;
    }

    public const string ProviderHttpClient = "mailgate.providers";

    /// <summary>
    /// Every real provider type, each building its senders with an HttpClient from IHttpClientFactory (30 s timeout, connections renewed every
    /// five minutes). Which of them are used, and with which credentials, is data in the database.
    /// </summary>
    private static void AddProviderAdapters(IServiceCollection services)
    {
        services.AddHttpClient(ProviderHttpClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        foreach (var index in Enumerable.Range(0, ProviderAdapters.All(() => new HttpClient()).Count))
        {
            services.AddSingleton<IProviderAdapter>(sp =>
            {
                var factory = sp.GetRequiredService<IHttpClientFactory>();
                return ProviderAdapters.All(() => factory.CreateClient(ProviderHttpClient))[index];
            });
        }
    }

    private static MailgateOptions Options(IServiceProvider sp) => sp.GetRequiredService<IOptions<MailgateOptions>>().Value;
}
