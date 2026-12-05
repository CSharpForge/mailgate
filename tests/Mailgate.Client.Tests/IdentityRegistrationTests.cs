using Mailgate.Client.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mailgate.Client.Tests;

public class IdentityRegistrationTests
{
    private sealed class OtherUser : IdentityUser;

    private sealed class PreviousSender : IEmailSender
    {
        public Task SendEmailAsync(string email, string subject, string htmlMessage) => Task.CompletedTask;
    }

    private static ServiceProvider Build(Action<IServiceCollection>? before = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMailgateClient, FakeMailgateClient>();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        before?.Invoke(services);
        services.AddMailgateEmailSender();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void It_replaces_an_existing_email_sender()
    {
        using var provider = Build(s => s.AddSingleton<IEmailSender, PreviousSender>());

        Assert.IsType<MailgateEmailSender>(provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void It_registers_the_generic_sender_for_any_user_type()
    {
        using var provider = Build();

        Assert.IsType<MailgateEmailSender<IdentityUser>>(provider.GetRequiredService<IEmailSender<IdentityUser>>());
        Assert.IsType<MailgateEmailSender<OtherUser>>(provider.GetRequiredService<IEmailSender<OtherUser>>());
    }
}
