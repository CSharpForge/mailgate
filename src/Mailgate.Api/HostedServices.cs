using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Mailgate.Api;

/// <summary>Refuses to start with settings that could never work, so mistakes show up at startup, not as lost mail.</summary>
public sealed class StartupChecks(IConfiguration configuration, IOptions<MailgateOptions> options, AccessPolicy access, ILogger<StartupChecks> logger) : IHostedService
{
    /// <summary>Settings that used to hold providers. They are ignored now: providers are set up in the admin interface (PRV-001).</summary>
    public static readonly string[] RetiredSections =
    [
        "Mailgate:Rotation", "Mailgate:Sender", "Mailgate:Webhooks", "Mailgate:Brevo", "Mailgate:Mailjet", "Mailgate:Mailtrap",
        "Mailgate:Resend", "Mailgate:Smtp2go", "Mailgate:Mailgun", "Mailgate:ElasticEmail", "Mailgate:MailerSend",
    ];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        options.Value.Retention.Validate();
        options.Value.DomainHealth.Validate();

        if (access.Allowed.OpensToEveryone)
        {
            logger.LogWarning(
                "The API is open to every network (Mailgate:Access:AllowedNetworks includes everything). Only the API keys protect it.");
        }

        foreach (var section in RetiredSections.Where(s => configuration.GetSection(s).GetChildren().Any(c => !string.IsNullOrEmpty(c.Value) || c.GetChildren().Any())))
        {
            logger.LogWarning(
                "The setting {Section} is ignored: providers and their keys are set up on the admin interface's Providers page, and each site's From address on its Sites page. Remove it from the configuration.",
                section);
        }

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
/// Loads the providers set up in the admin interface (after the migrations), and says in the log what cannot be sent yet: nothing at all
/// while no provider is set up (PRV-002), a stored provider that cannot be used (PRV-014, without any value), and providers whose bounces
/// are not tracked because they have no webhook secret.
/// </summary>
public sealed class ProvidersStartup(ProviderRoster roster, IEnumerable<IProviderAdapter> adapters, ILogger<ProvidersStartup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var snapshot = await roster.RefreshAsync(cancellationToken);
        ProviderLog.Report(snapshot, logger);

        if (snapshot.Rotation.Count == 0)
        {
            logger.LogWarning(
                "No provider is set up yet: messages are accepted and wait in the queue until you add one on the admin interface's Providers page (/admin/providers).");
            return;
        }

        var withWebhooks = adapters.Where(a => a.HasWebhooks).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in snapshot.Rotation.Where(p => withWebhooks.Contains(p.Name) && !snapshot.Receivers.ContainsKey(p.Name)))
        {
            logger.LogWarning(
                "No webhook secret is set for provider '{Provider}': its bounces, complaints and unsubscribes will not be tracked.",
                provider.Name);
        }

        logger.LogInformation("{Count} providers loaded, in this order: {Providers}", snapshot.Rotation.Count, string.Join(", ", snapshot.Rotation.Select(p => p.Name)));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Logs the providers that are stored but cannot be used, by name and reason only (never a value).</summary>
public static class ProviderLog
{
    public static void Report(ProviderSnapshot snapshot, ILogger logger)
    {
        foreach (var (name, reason) in snapshot.Problems)
        {
            logger.LogError("Provider '{Provider}' is not used: {Reason}", name, reason);
        }
    }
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
                s.Id, s.DisplayName, s.ReplyTo, s.ApiKeySha256, s.RatePerMinute, s.AllowedNetworks.ToList(), Enabled: true, now, now,
                string.IsNullOrWhiteSpace(s.FromAddress) ? null : s.FromAddress.Trim()))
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

/// <summary>
/// Checks every sending domain two minutes after start and then every Mailgate:DomainHealth:IntervalHours (DOM-023); a failed run is
/// logged by type and reason and tried again an hour later. Off when Mailgate:DomainHealth:Enabled is false.
/// </summary>
public sealed class DomainHealthHostedService(
    Mailgate.Core.Domains.DomainHealthMonitor monitor,
    IOptions<MailgateOptions> options,
    ILogger<DomainHealthHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value.DomainHealth;
        if (!settings.Enabled)
        {
            logger.LogInformation("The timed domain health check is off (Mailgate:DomainHealth:Enabled is false).");
            return;
        }

        var loop = new PeriodicLoop(
            async ct =>
            {
                var reports = await monitor.RunAllAsync(ct);
                logger.LogInformation(
                    "Domain health: checked {Domains} domains, {Problems} with a warning or error",
                    reports.Count,
                    reports.Count(r => r.Worst >= Mailgate.Core.Domains.FindingSeverity.Warning));
            },
            TimeSpan.FromMinutes(2),
            TimeSpan.FromHours(settings.IntervalHours),
            TimeSpan.FromHours(1),
            new TaskDelayer(),
            ex => logger.LogError("Domain health check failed: {ExceptionType}: {Reason}", ex.GetType().Name, ex.Message));

        await loop.RunAsync(stoppingToken);
    }
}

/// <summary>Posts queued alerts to every enabled channel in the background (docs/specs/alerts.md ALR-007).</summary>
public sealed class AlertsHostedService(Mailgate.Core.Alerts.AlertHub hub) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => hub.RunAsync(stoppingToken);
}

/// <summary>
/// Loads the alert channels at start, after a one-time import of Mailgate:Alerts:DiscordWebhookUrl when no channel exists yet (ALR-001).
/// The webhook URL is never logged.
/// </summary>
public sealed class AlertsStartup(
    Mailgate.Core.Alerts.IAlertChannelStore store,
    Mailgate.Core.Alerts.AlertHub hub,
    IConfiguration configuration,
    ILogger<AlertsStartup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var webhook = configuration[Mailgate.Infrastructure.Alerts.DiscordWebhook.SettingName];
        if (!string.IsNullOrWhiteSpace(webhook))
        {
            if ((await store.ListAsync(cancellationToken)).Count > 0)
            {
                logger.LogWarning("{Setting} is set but alert channels are already set up on the Alerts page, so it is ignored. Remove it from the configuration.", Mailgate.Infrastructure.Alerts.DiscordWebhook.SettingName);
            }
            else if (!Mailgate.Infrastructure.Alerts.DiscordWebhook.IsValid(webhook))
            {
                logger.LogWarning("{Setting} is not a Discord webhook URL, so it was not imported. Set up the channel on the Alerts page.", Mailgate.Infrastructure.Alerts.DiscordWebhook.SettingName);
            }
            else
            {
                await store.AddAsync(new Mailgate.Core.Alerts.AlertChannelSettings(Mailgate.Infrastructure.Alerts.DiscordAlertChannelType.Name, "Discord", Enabled: true, webhook.Trim()), cancellationToken);
                logger.LogInformation("Imported {Setting} as the alert channel \"Discord\". Manage it on the Alerts page; you can remove the setting.", Mailgate.Infrastructure.Alerts.DiscordWebhook.SettingName);
            }
        }

        await hub.RefreshAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
