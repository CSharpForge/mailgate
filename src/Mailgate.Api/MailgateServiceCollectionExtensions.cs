using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Core.Delivery;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Delivery;
using Mailgate.Core.Suppression;
using Mailgate.Infrastructure.Providers.Brevo;
using Mailgate.Infrastructure.Suppression;
using Mailgate.Infrastructure.Providers.Mailjet;
using Mailgate.Infrastructure.Providers.Mailtrap;
using Mailgate.Infrastructure.Providers.Resend;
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
        services.AddSingleton(TimeProvider.System);

        services.AddDbContextFactory<MailgateDbContext>((sp, options) =>
            options.UseSqlServer(sp.GetRequiredService<IConfiguration>().GetConnectionString("Default")));

        services.AddSingleton(sp => new SqlMessageStore(
            sp.GetRequiredService<IDbContextFactory<MailgateDbContext>>(),
            TimeSpan.FromMinutes(Options(sp).Worker.LeaseTimeoutMinutes)));
        services.AddSingleton<IMessageEnqueuer>(sp => sp.GetRequiredService<SqlMessageStore>());
        services.AddSingleton<IMessageWorkQueue>(sp => sp.GetRequiredService<SqlMessageStore>());
        services.AddSingleton<IMessageReader>(sp => sp.GetRequiredService<SqlMessageStore>());
        services.AddSingleton<IUsageStore, SqlUsageStore>();
        services.AddSingleton<IDeliveryStore, SqlDeliveryStore>();
        services.AddSingleton<ISuppressionList, SqlSuppressionList>();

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

        services.AddSingleton(sp => new ApiKeyAuthenticator(
            Options(sp).Sites.Select(s => new Site(s.Id, s.DisplayName, s.ReplyTo, s.ApiKeySha256, s.RatePerMinute))));

        services.AddSingleton(sp => new EmailSubmissionService(
            sp.GetRequiredService<IMessageEnqueuer>(),
            sp.GetRequiredService<IMessageReader>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ISuppressionList>()));

        AddProviderAdapters(services, configuration);

        // Order matters: checks first, then migrations, then the worker.
        services.AddHostedService<StartupChecks>();
        services.AddHostedService<MigrationService>();
        services.AddHostedService<DispatchHostedService>();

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
