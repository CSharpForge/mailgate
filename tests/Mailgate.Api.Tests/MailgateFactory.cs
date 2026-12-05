using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Sites;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mailgate.Api.Tests;

/// <summary>The real application with in-memory stores and a scripted provider, so tests need no database.</summary>
public sealed class MailgateFactory : WebApplicationFactory<Program>
{
    public const string KeyA = "test-key-for-site-a-0123456789abcdef";
    public const string KeyB = "test-key-for-site-b-0123456789abcdef";
    public const string KeyLimited = "test-key-for-limited-site-0123456789abcdef";

    public InMemoryWorkQueue Queue { get; } = new();

    public InMemoryUsageStore Usage { get; } = new();

    public InMemorySuppressionList Suppressions { get; } = new();

    /// <summary>Where the sites live (the in-memory stand-in for the Sites table). Fill it before the first request to start with stored sites.</summary>
    public InMemorySiteStore SiteStore { get; } = new();

    /// <summary>When false, no Mailgate:Sites settings are given, so only the store holds sites.</summary>
    public bool ConfigureSites { get; init; } = true;

    /// <summary>Turns the admin interface on (it is off by default). Needs a real database: use UseInMemoryStores = false.</summary>
    public bool AdminEnabled { get; init; }

    /// <summary>Replaces the application's clock, so a test can move time (session expiry, lockouts).</summary>
    public TimeProvider? Clock { get; init; }

    public ScriptedProvider Provider { get; } = new("test");

    /// <summary>Names of further scripted providers to register (they must also be listed in the rotation settings).</summary>
    public string[] ExtraProviders { get; init; } = [];

    /// <summary>Off by default so tests can look at queued messages before anything sends them.</summary>
    public bool WorkerEnabled { get; init; }

    public bool RegisterProvider { get; init; } = true;

    public bool ConfigureProviders { get; init; } = true;

    public bool UseInMemoryStores { get; init; } = true;

    public bool DeliveryStoreFails { get; init; }

    /// <summary>What the health check sees when it asks the database.</summary>
    public bool DatabaseHealthy { get; init; } = true;

    /// <summary>Every log line written by the application.</summary>
    public CapturingLoggerProvider Logs { get; } = new();

    public string? SiteAHash { get; init; }

    public Dictionary<string, string> ExtraSettings { get; } = new();

    /// <summary>Settings added after everything else, like environment variables or user-secrets (they override a config file).</summary>
    public Dictionary<string, string> LateSettings { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        var settings = new Dictionary<string, string>
        {
            ["Mailgate:ApplyMigrations"] = UseInMemoryStores ? "false" : "true",
            ["Mailgate:Worker:Enabled"] = WorkerEnabled ? "true" : "false",
            ["Mailgate:Worker:IdleDelaySeconds"] = "0.05",
            ["Mailgate:Worker:ErrorDelaySeconds"] = "0.05",
        };

        if (ConfigureSites)
        {
            settings["Mailgate:Sites:0:Id"] = "site-a";
            settings["Mailgate:Sites:0:DisplayName"] = "Site A";
            settings["Mailgate:Sites:0:ReplyTo"] = "reply-a@example.test";
            settings["Mailgate:Sites:0:ApiKeySha256"] = SiteAHash ?? ApiKeyAuthenticator.Hash(KeyA);
            settings["Mailgate:Sites:0:RatePerMinute"] = "100";
            settings["Mailgate:Sites:1:Id"] = "site-b";
            settings["Mailgate:Sites:1:DisplayName"] = "Site B";
            settings["Mailgate:Sites:1:ApiKeySha256"] = ApiKeyAuthenticator.Hash(KeyB);
            settings["Mailgate:Sites:1:RatePerMinute"] = "100";
            settings["Mailgate:Sites:2:Id"] = "site-limited";
            settings["Mailgate:Sites:2:DisplayName"] = "Limited";
            settings["Mailgate:Sites:2:ApiKeySha256"] = ApiKeyAuthenticator.Hash(KeyLimited);
            settings["Mailgate:Sites:2:RatePerMinute"] = "2";
        }

        if (AdminEnabled)
        {
            settings["Mailgate:Admin:Enabled"] = "true";
        }

        if (ConfigureProviders)
        {
            settings["Mailgate:Rotation:Providers:0:Name"] = "test";
            settings["Mailgate:Rotation:Providers:0:Limit"] = "1000";
            settings["Mailgate:Rotation:Providers:0:Window"] = "Daily";
        }

        foreach (var (key, value) in ExtraSettings)
        {
            settings[key] = value;
        }

        foreach (var (key, value) in settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(LateSettings.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value))));

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, SimulatedCallerStartupFilter>();
            if (Clock is not null)
            {
                services.AddSingleton(Clock);
            }

            services.AddLogging(logging => logging.AddProvider(Logs));
            if (UseInMemoryStores)
            {
                services.AddSingleton<IMessageEnqueuer>(Queue);
                services.AddSingleton<IMessageWorkQueue>(Queue);
                services.AddSingleton<IMessageReader>(Queue);
                services.AddSingleton<IMessageRetention>(Queue);
                services.AddSingleton<IUsageStore>(Usage);
                services.AddSingleton<ISiteStore>(SiteStore);
                services.AddSingleton<Mailgate.Core.Suppression.ISuppressionList>(Suppressions);
                services.AddSingleton<Mailgate.Core.Delivery.IDeliveryStore>(
                    DeliveryStoreFails ? new FailingDeliveryStore() : new InMemoryDeliveryStore(Queue));
                services.AddSingleton<Mailgate.Core.Webhooks.IWebhookReceiver>(new FakeWebhookReceiver());
                services.AddSingleton<IReadinessCheck>(new FakeReadinessCheck(DatabaseHealthy));
            }

            if (RegisterProvider)
            {
                services.AddSingleton<IEmailProvider>(Provider);
            }

            foreach (var name in ExtraProviders)
            {
                services.AddSingleton<IEmailProvider>(new ScriptedProvider(name));
            }
        });
    }
}
