using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Mailgate.Client;

public static class MailgateClientServiceCollectionExtensions
{
    private const string HttpClientName = "mailgate";

    /// <summary>
    /// Registers <see cref="IMailgateClient"/>. Settings are read from the "Mailgate" section (BaseAddress, ApiKey, and optionally
    /// Timeout, MaxRetries, RetryDelay) and checked when the application starts.
    /// </summary>
    public static IServiceCollection AddMailgateClient(this IServiceCollection services, IConfiguration configuration, string sectionName = "Mailgate")
    {
        services.AddOptions<MailgateClientOptions>().Bind(configuration.GetSection(sectionName)).ValidateOnStart();
        return Register(services, sectionName);
    }

    /// <summary>Registers <see cref="IMailgateClient"/> with settings given in code.</summary>
    public static IServiceCollection AddMailgateClient(this IServiceCollection services, Action<MailgateClientOptions> configure)
    {
        services.AddOptions<MailgateClientOptions>().Configure(configure).ValidateOnStart();
        return Register(services, "Mailgate");
    }

    private static IServiceCollection Register(IServiceCollection services, string sectionName)
    {
        services.AddSingleton<IValidateOptions<MailgateClientOptions>>(new MailgateClientOptionsValidator(sectionName));

        services.AddHttpClient(HttpClientName)
            .ConfigureHttpClient((sp, http) => http.Timeout = sp.GetRequiredService<IOptions<MailgateClientOptions>>().Value.Timeout);

        services.AddTransient<IMailgateClient>(sp => new MailgateClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName),
            sp.GetRequiredService<IOptions<MailgateClientOptions>>().Value,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<MailgateClient>()));

        return services;
    }
}
