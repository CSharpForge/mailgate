using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Mailgate.Client.Identity;

public static class MailgateIdentityServiceCollectionExtensions
{
    /// <summary>
    /// Makes ASP.NET Core Identity send its emails through mailgate. Call it after AddIdentity / AddDefaultIdentity and after
    /// <c>AddMailgateClient</c>. It replaces any existing <c>IEmailSender</c> and <c>IEmailSender&lt;TUser&gt;</c> registration.
    /// </summary>
    public static IServiceCollection AddMailgateEmailSender(this IServiceCollection services)
    {
        services.RemoveAll<IEmailSender>();
        // Identity registers a closed IEmailSender<TUser> per user type; those would win over an open generic, so remove them too.
        foreach (var existing in services.Where(d => d.ServiceType.IsGenericType && d.ServiceType.GetGenericTypeDefinition() == typeof(IEmailSender<>)).ToList())
        {
            services.Remove(existing);
        }

        services.AddSingleton<IEmailSender, MailgateEmailSender>();
        services.AddSingleton(typeof(IEmailSender<>), typeof(MailgateEmailSender<>));
        return services;
    }
}
