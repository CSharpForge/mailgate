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

        // Building these validates site ids, key hashes, rate limits, quotas and duplicate provider names.
        _ = services.GetRequiredService<ApiKeyAuthenticator>();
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
