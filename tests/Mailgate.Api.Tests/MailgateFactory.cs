using Mailgate.Core.Providers;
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

    /// <summary>When true, the configured site-b has no From address (a site seeded before every site needed one, SIT-010).</summary>
    public bool SiteBWithoutFromAddress { get; init; }

    /// <summary>Turns the admin interface on (tests switch it off unless they need it; the application's default is on). Needs a real database: use UseInMemoryStores = false.</summary>
    public bool AdminEnabled { get; init; }

    /// <summary>When true, Mailgate:Admin:Enabled is not given at all, so the application's default applies.</summary>
    public bool LeaveAdminSettingUnset { get; init; }

    /// <summary>Replaces the application's clock, so a test can move time (session expiry, lockouts).</summary>
    public TimeProvider? Clock { get; init; }

    public ScriptedProvider Provider { get; } = new("test");

    /// <summary>Where the providers live (the in-memory stand-in for the Providers table, used with UseInMemoryStores).</summary>
    public InMemoryProviderStore ProviderStore { get; } = new();

    /// <summary>The From address of the configured sites (each site has its own; there is no shared one, SIT-010).</summary>
    public const string SenderAddress = "no-reply@mail.example.test";

    public const string SenderDomain = "mail.example.test";

    /// <summary>A valid secrets key for tests (Mailgate:Secrets:Key).</summary>
    public const string SecretsKey = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    /// <summary>Names of further scripted providers to register and set up after "test", each with a limit of 1000 a day.</summary>
    public string[] ExtraProviders { get; init; } = [];

    /// <summary>Names of fake provider types that can set up domains (their optional DomainKey must be stored); not set up in the store.</summary>
    public string[] DomainProviders { get; init; } = [];

    /// <summary>The fake domain providers by name, to script their answers.</summary>
    public Dictionary<string, FakeDomainAdapter> DomainAdapters { get; } = [];

    /// <summary>Cloudflare as the tests see it: no test ever calls the real API.</summary>
    public FakeDnsZones DnsZones { get; } = new();

    /// <summary>Public DNS as the tests see it: no test ever asks Cloudflare's resolver.</summary>
    public FakePublicDns PublicDns { get; } = new();

    /// <summary>Where domain health results live with UseInMemoryStores.</summary>
    public InMemoryDomainHealthStore DomainHealth { get; } = new();

    /// <summary>Where templates live with UseInMemoryStores.</summary>
    public InMemoryTemplateStore Templates { get; } = new();

    /// <summary>The only alert channel type in tests (named "discord"): it records posts, so no test ever posts to Discord.</summary>
    public FakeAlertChannelType AlertTypes { get; } = new();

    /// <summary>Where alert channels live with UseInMemoryStores.</summary>
    public InMemoryAlertChannelStore AlertChannels { get; } = new();

    /// <summary>Off by default so tests can look at queued messages before anything sends them.</summary>
    public bool WorkerEnabled { get; init; }

    /// <summary>
    /// When true (the default), the From address and the "test" provider (plus ExtraProviders) are set up in the store at start, as the
    /// owner would do on the Providers page. When false, mailgate starts with nothing set up.
    /// </summary>
    public bool SeedProviders { get; init; } = true;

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
            ["Mailgate:Secrets:Key"] = SecretsKey,
        };

        if (!LeaveAdminSettingUnset)
        {
            settings["Mailgate:Admin:Enabled"] = AdminEnabled ? "true" : "false";
        }

        if (ConfigureSites)
        {
            settings["Mailgate:Sites:0:Id"] = "site-a";
            settings["Mailgate:Sites:0:DisplayName"] = "Site A";
            settings["Mailgate:Sites:0:ReplyTo"] = "reply-a@example.test";
            settings["Mailgate:Sites:0:ApiKeySha256"] = SiteAHash ?? ApiKeyAuthenticator.Hash(KeyA);
            settings["Mailgate:Sites:0:FromAddress"] = SenderAddress;
            settings["Mailgate:Sites:0:RatePerMinute"] = "100";
            settings["Mailgate:Sites:1:Id"] = "site-b";
            settings["Mailgate:Sites:1:DisplayName"] = "Site B";
            settings["Mailgate:Sites:1:ApiKeySha256"] = ApiKeyAuthenticator.Hash(KeyB);
            if (!SiteBWithoutFromAddress)
            {
                settings["Mailgate:Sites:1:FromAddress"] = SenderAddress;
            }

            settings["Mailgate:Sites:1:RatePerMinute"] = "100";
            settings["Mailgate:Sites:2:Id"] = "site-limited";
            settings["Mailgate:Sites:2:DisplayName"] = "Limited";
            settings["Mailgate:Sites:2:ApiKeySha256"] = ApiKeyAuthenticator.Hash(KeyLimited);
            settings["Mailgate:Sites:2:FromAddress"] = SenderAddress;
            settings["Mailgate:Sites:2:RatePerMinute"] = "2";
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
                services.AddSingleton<IProviderStore>(ProviderStore);
                services.AddSingleton<IReadinessCheck>(new FakeReadinessCheck(DatabaseHealthy));
                services.AddSingleton<Mailgate.Core.Domains.IDnsSettings>(new InMemoryDnsSettings());
                services.AddSingleton<Mailgate.Core.Domains.IDomainHealthStore>(DomainHealth);
                services.AddSingleton<Mailgate.Core.Templates.ITemplateStore>(Templates);

                // No database here, so the sign-in keys stay in memory (with a database they are stored, ADM-074).
                Microsoft.AspNetCore.DataProtection.DataProtectionBuilderExtensions.UseEphemeralDataProtectionProvider(
                    Microsoft.Extensions.DependencyInjection.DataProtectionServiceCollectionExtensions.AddDataProtection(services));
            }

            services.AddSingleton<Mailgate.Core.Domains.IDnsZonesFactory>(DnsZones);
            services.AddSingleton<Mailgate.Core.Domains.IPublicDns>(PublicDns);
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<Mailgate.Core.Alerts.IAlertChannelType>(services);
            services.AddSingleton<Mailgate.Core.Alerts.IAlertChannelType>(AlertTypes);
            if (UseInMemoryStores)
            {
                services.AddSingleton<Mailgate.Core.Alerts.IAlertChannelStore>(AlertChannels);
            }
            foreach (var name in DomainProviders)
            {
                var adapter = new FakeDomainAdapter(name, new FakeDomainSetup(
                    new Mailgate.Core.Domains.RequiredRecord(new Mailgate.Core.Domains.DnsRecord("TXT", name + "._domainkey", "p=" + name), "DKIM"),
                    new Mailgate.Core.Domains.RequiredRecord(new Mailgate.Core.Domains.DnsRecord("TXT", "@", "v=spf1 include:spf." + name + ".test ~all"), "SPF")));
                DomainAdapters[name] = adapter;
                services.AddSingleton<IProviderAdapter>(adapter);
            }

            // The fake provider types: "test" sends through Provider and its webhooks use FakeWebhookReceiver.
            services.AddSingleton<IProviderAdapter>(new FakeProviderAdapter("test", sender: Provider, receiver: _ => new FakeWebhookReceiver()));
            foreach (var name in ExtraProviders)
            {
                services.AddSingleton<IProviderAdapter>(new FakeProviderAdapter(name));
            }

            if (SeedProviders)
            {
                // Runs after the migrations and before the providers are loaded, like an owner who set them up before this start.
                var index = services.ToList().FindIndex(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) && d.ImplementationType == typeof(ProvidersStartup));
                services.Insert(index, ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                    new ProviderSeeder(sp.GetRequiredService<IProviderStore>(), ["test", .. ExtraProviders])));
            }
        });
    }
}

/// <summary>Sets up the named fake providers (limit 1000 a day, webhook secret "ok"), unless they exist already.</summary>
internal sealed class ProviderSeeder(IProviderStore store, string[] names) : Microsoft.Extensions.Hosting.IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var name in names)
        {
            await store.AddAsync(
                new ProviderSettings(
                    name,
                    new QuotaPolicy(1000, QuotaWindow.Daily),
                    new Dictionary<string, string> { ["ApiKey"] = "key-" + name, ["Region"] = "US" },
                    "ok",
                    [MailgateFactory.SenderDomain]), // ROT-015: a provider sends only for the domains it lists
                cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
