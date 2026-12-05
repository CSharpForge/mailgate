using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Infrastructure.Data;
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

        // Order matters: checks first, then migrations, then the worker.
        services.AddHostedService<StartupChecks>();
        services.AddHostedService<MigrationService>();
        services.AddHostedService<DispatchHostedService>();

        return services;
    }

    private static MailgateOptions Options(IServiceProvider sp) => sp.GetRequiredService<IOptions<MailgateOptions>>().Value;
}
