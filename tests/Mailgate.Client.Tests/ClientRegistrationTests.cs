using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Mailgate.Client.Tests;

public class ClientRegistrationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void The_client_is_registered_from_the_mailgate_section_of_the_configuration()
    {
        var services = new ServiceCollection();
        services.AddMailgateClient(Config(("Mailgate:BaseAddress", "https://mail.example.test/"), ("Mailgate:ApiKey", "not-a-real-key"), ("Mailgate:MaxRetries", "5")));
        using var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<IMailgateClient>();
        var options = provider.GetRequiredService<IOptions<MailgateClientOptions>>().Value;

        Assert.IsType<MailgateClient>(client);
        Assert.Equal(new Uri("https://mail.example.test/"), options.BaseAddress);
        Assert.Equal(5, options.MaxRetries);
    }

    [Fact]
    public void A_different_section_name_can_be_used()
    {
        var services = new ServiceCollection();
        services.AddMailgateClient(Config(("Email:BaseAddress", "https://mail.example.test/"), ("Email:ApiKey", "not-a-real-key")), "Email");
        using var provider = services.BuildServiceProvider();

        Assert.Equal("not-a-real-key", provider.GetRequiredService<IOptions<MailgateClientOptions>>().Value.ApiKey);
    }

    [Fact]
    public void Options_can_also_be_given_in_code()
    {
        var services = new ServiceCollection();
        services.AddMailgateClient(o =>
        {
            o.BaseAddress = new Uri("https://mail.example.test/mail");
            o.ApiKey = "not-a-real-key";
        });
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IMailgateClient>());
    }

    [Fact]
    public void Missing_settings_fail_with_a_message_naming_them()
    {
        var services = new ServiceCollection();
        services.AddMailgateClient(Config());
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<MailgateClientOptions>>().Value);

        Assert.Contains("Mailgate:BaseAddress", error.Message);
        Assert.Contains("Mailgate:ApiKey", error.Message);
    }

    [Fact]
    public void Settings_are_checked_when_the_application_starts()
    {
        var services = new ServiceCollection();
        services.AddMailgateClient(Config());
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains("Mailgate:ApiKey", error.Message);
    }
}
