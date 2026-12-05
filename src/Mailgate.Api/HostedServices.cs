using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Mailgate.Api;

/// <summary>Refuses to start with a configuration that could never send, so mistakes show up at startup, not as lost mail.</summary>
public sealed class StartupChecks(IServiceProvider services, IOptions<MailgateOptions> options, AccessPolicy access, ILogger<StartupChecks> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        options.Value.Retention.Validate();

        var configured = options.Value.Rotation.Providers;
        if (configured.Count == 0)
        {
            throw new InvalidOperationException("No providers are configured. Add at least one under Mailgate:Rotation:Providers.");
        }

        var adapters = services.GetServices<IEmailProvider>().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in configured.Where(p => !adapters.Contains(p.Name)))
        {
            throw new InvalidOperationException(
                $"Provider '{provider.Name}' is configured for rotation but no adapter is registered for it.");
        }

        if (access.Allowed.OpensToEveryone)
        {
            logger.LogWarning(
                "The API is open to every network (Mailgate:Access:AllowedNetworks includes everything). Only the API keys protect it.");
        }

        // Building the receivers validates the webhook secrets; a provider without one cannot report bounces.
        var receivers = services.GetServices<IWebhookReceiver>().Select(r => r.Provider).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in configured.Where(p => !receivers.Contains(p.Name)))
        {
            logger.LogWarning(
                "No webhook secret is set for provider '{Provider}': its bounces, complaints and unsubscribes will not be tracked.",
                provider.Name);
        }

        // Building this validates quotas and duplicate provider names. Sites are checked when they are loaded (SitesStartup).
        _ = services.GetRequiredService<IProviderSelector>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Creates or updates the database schema at startup (single instance, so no migration race).</summary>
public sealed class MigrationService(IServiceProvider services, IOptions<MailgateOptions> options) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.ApplyMigrations)
        {
            return;
        }

        var factory = services.GetRequiredService<IDbContextFactory<MailgateDbContext>>();
        await using var context = factory.CreateDbContext();
        await context.Database.MigrateAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Gets the sites ready before anything is served. On the first start with an empty database, the sites in Mailgate:Sites are
/// stored once (keeping their key hashes); after that the database is the only source and that setting is ignored with a warning.
/// A site that breaks a rule stops the start, naming the site. Then the stored sites are loaded for the key check.
/// </summary>
public sealed class SitesStartup(
    ISiteStore store,
    SiteDirectory directory,
    IOptions<MailgateOptions> options,
    TimeProvider time,
    ILogger<SitesStartup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var configured = options.Value.Sites
            .Select(s => new SiteRecord(
                s.Id, s.DisplayName, s.ReplyTo, s.ApiKeySha256, s.RatePerMinute, s.AllowedNetworks.ToList(), Enabled: true, now, now))
            .ToList();

        var seeded = await SiteSeeder.SeedAsync(store, configured, cancellationToken);
        switch (seeded.Outcome)
        {
            case SiteSeedOutcome.Imported:
                logger.LogInformation(
                    "Imported {Count} sites from Mailgate:Sites into the database. From now on the database is the only source of sites; you can remove Mailgate:Sites from the configuration.",
                    seeded.Imported);
                break;
            case SiteSeedOutcome.IgnoredStoreHasSites:
                logger.LogWarning(
                    "Mailgate:Sites is set but the database already has sites, so the setting is ignored. Remove it from the configuration.");
                break;
        }

        await directory.RefreshAsync(cancellationToken);
        logger.LogInformation("{Count} sites loaded", directory.Count);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Runs the dispatch loop for the life of the application.</summary>
public sealed class DispatchHostedService(
    IServiceProvider services,
    IOptions<MailgateOptions> options,
    ILogger<DispatchHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var worker = options.Value.Worker;
        if (!worker.Enabled)
        {
            logger.LogWarning("The worker is disabled: messages are accepted but not sent.");
            return;
        }

        var loop = new DispatchLoop(
            services.GetRequiredService<IMessageDispatcher>(),
            new DispatchLoopOptions(TimeSpan.FromSeconds(worker.IdleDelaySeconds), TimeSpan.FromSeconds(worker.ErrorDelaySeconds)),
            new TaskDelayer(),
            // Type and message only: never log message content.
            ex => logger.LogError("Dispatch failed: {ExceptionType}: {Reason}", ex.GetType().Name, ex.Message));

        await loop.RunAsync(stoppingToken);
    }
}

/// <summary>
/// Cleans up old messages once at start and then once a day (ADM-060): content is erased after Mailgate:Retention:ContentDays and the
/// message is deleted after RowDays. It logs counts only, and a failed run is logged and tried again an hour later.
/// </summary>
public sealed class RetentionHostedService(
    IServiceProvider services,
    IOptions<MailgateOptions> options,
    TimeProvider time,
    ILogger<RetentionHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retention = options.Value.Retention;
        var job = new RetentionJob(
            services.GetRequiredService<IMessageRetention>(),
            TimeSpan.FromDays(retention.ContentDays),
            TimeSpan.FromDays(retention.RowDays),
            time);

        var loop = new RetentionLoop(
            job,
            TimeSpan.FromDays(1),
            TimeSpan.FromHours(1),
            new TaskDelayer(),
            result => logger.LogInformation("Retention: erased the content of {Blanked} messages and deleted {Deleted} messages", result.Blanked, result.Deleted),
            // Type and message only: never log message content.
            ex => logger.LogError("Retention failed: {ExceptionType}: {Reason}", ex.GetType().Name, ex.Message));

        await loop.RunAsync(stoppingToken);
    }
}
