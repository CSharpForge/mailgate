using Mailgate.Core.Alerts;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgate.Api.Tests;

/// <summary>ALR-001: the webhook setting is imported once as a channel, then ignored; a bad one is never imported or logged.</summary>
public class AlertsStartupTests
{
    private const string Url = "https://discord.com/api/webhooks/1/not-a-real-webhook-token";

    [Fact]
    public async Task Without_the_setting_or_a_channel_there_are_no_alerts()
    {
        using var factory = new MailgateFactory();
        using var _ = factory.CreateClient();

        Assert.Empty(await factory.AlertChannels.ListAsync());
        Assert.False(factory.Services.GetRequiredService<IAlertSink>().Enabled);
    }

    [Fact]
    public async Task The_setting_is_imported_once_as_an_enabled_discord_channel_without_logging_the_url()
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Alerts:DiscordWebhookUrl"] = Url;
        using var _ = factory.CreateClient();

        var channel = Assert.Single(await factory.AlertChannels.ListAsync());
        Assert.Equal(("discord", "Discord", true, Url), (channel.Type, channel.Name, channel.Enabled, channel.Target));
        Assert.True(factory.Services.GetRequiredService<IAlertSink>().Enabled);
        Assert.Contains(factory.Logs.Lines, l => l.Contains("Imported Mailgate:Alerts:DiscordWebhookUrl", StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Logs.Lines, l => l.Contains("not-a-real-webhook-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_channels_already_set_up_the_setting_is_ignored_with_a_warning()
    {
        using var factory = new MailgateFactory();
        await factory.AlertChannels.AddAsync(new AlertChannelSettings("discord", "Ops", true, "https://discord.com/api/webhooks/2/other"));
        factory.ExtraSettings["Mailgate:Alerts:DiscordWebhookUrl"] = Url;
        using var _ = factory.CreateClient();

        Assert.Equal(["Ops"], (await factory.AlertChannels.ListAsync()).Select(c => c.Name));
        Assert.Contains(factory.Logs.Lines, l => l.Contains("is ignored", StringComparison.Ordinal) && l.Contains("Mailgate:Alerts:DiscordWebhookUrl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_value_that_is_not_a_discord_webhook_is_not_imported_and_not_logged()
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Alerts:DiscordWebhookUrl"] = "https://example.test/api/webhooks/1/not-a-real-webhook-token";
        using var _ = factory.CreateClient();

        Assert.Empty(await factory.AlertChannels.ListAsync());
        Assert.Contains(factory.Logs.Lines, l => l.Contains("was not imported", StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Logs.Lines, l => l.Contains("not-a-real-webhook-token", StringComparison.Ordinal));
    }
}
