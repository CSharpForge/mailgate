namespace Mailgate.Api.Tests;

/// <summary>DOM-023: the timed domain health check's settings as the application reads them.</summary>
public class DomainHealthSettingsTests
{
    [Fact]
    public void The_check_is_on_and_runs_every_24_hours_by_default()
    {
        var options = new DomainHealthOptions();

        Assert.Equal((true, 24), (options.Enabled, options.IntervalHours));
        options.Validate();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void An_interval_below_one_hour_stops_the_start_naming_the_setting(string hours)
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:DomainHealth:IntervalHours"] = hours;

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Mailgate:DomainHealth:IntervalHours", error.ToString());
    }

    [Fact]
    public async Task Switched_off_it_says_so_in_the_log_and_never_looks_anything_up()
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:DomainHealth:Enabled"] = "false";

        using var client = factory.CreateClient();
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!factory.Logs.Lines.Any(l => l.Contains("domain health check is off", StringComparison.Ordinal)))
        {
            Assert.True(DateTime.UtcNow < until, "The hosted service did not log that it is off.");
            await Task.Delay(25);
        }

        Assert.Empty(factory.PublicDns.Asked);
    }
}
