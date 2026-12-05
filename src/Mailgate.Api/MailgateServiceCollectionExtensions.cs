using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Providers.Brevo;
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
            sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton(sp => new ApiKeyAuthenticator(
            Options(sp).Sites.Select(s => new Site(s.Id, s.DisplayName, s.ReplyTo, s.ApiKeySha256, s.RatePerMinute))));

        services.AddSingleton(sp => new EmailSubmissionService(
            sp.GetRequiredService<IMessageEnqueuer>(),
            sp.GetRequiredService<IMessageReader>(),
            sp.GetRequiredService<TimeProvider>()));

        AddProviderAdapters(services, configuration);

        // Order matters: checks first, then migrations, then the worker.
        services.AddHostedService<StartupChecks>();
        services.AddHostedService<MigrationService>();
        services.AddHostedService<DispatchHostedService>();

        return services;
    }

    /// <summary>Registers the adapter for each real provider named in the rotation list.</summary>
    private static void AddProviderAdapters(IServiceCollection services, IConfiguration configuration)
    {
        var rotation = configuration.GetSection("Mailgate:Rotation:Providers").Get<List<ProviderOptions>>() ?? [];

        if (rotation.Any(p => string.Equals(p.Name, BrevoProvider.ProviderName, StringComparison.OrdinalIgnoreCase)))
        {
            services.AddSingleton(sp =>
            {
                var options = Options(sp);
                return new BrevoOptions { ApiKey = options.Brevo.ApiKey, SenderAddress = options.Sender.Address };
            });
            services.AddHttpClient<BrevoProvider>(client =>
                {
                    client.BaseAddress = new Uri("https://api.brevo.com/v3/");
                    client.Timeout = TimeSpan.FromSeconds(30);
                })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
            services.AddSingleton<IEmailProvider>(sp => sp.GetRequiredService<BrevoProvider>());
        }
    }

    private static MailgateOptions Options(IServiceProvider sp) => sp.GetRequiredService<IOptions<MailgateOptions>>().Value;
}
