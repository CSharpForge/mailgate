using Microsoft.Extensions.Options;

namespace Mailgate.Client.Tests;

public class MailgateClientOptionsTests
{
    private static MailgateClientOptions Valid() => new() { BaseAddress = new Uri("https://mail.example.test/"), ApiKey = "not-a-real-key" };

    private static ValidateOptionsResult Check(MailgateClientOptions options) => new MailgateClientOptionsValidator().Validate(null, options);

    [Fact]
    public void Valid_options_pass()
    {
        Assert.True(Check(Valid()).Succeeded);
    }

    [Fact]
    public void A_missing_address_names_the_setting()
    {
        var result = Check(new MailgateClientOptions { ApiKey = "k" });

        Assert.True(result.Failed);
        Assert.Contains("Mailgate:BaseAddress", string.Join(" ", result.Failures!));
    }

    [Theory]
    [InlineData("/relative/path")]
    [InlineData("ftp://mail.example.test/")]
    [InlineData("http://mail.example.test/")]
    [InlineData("http://192.168.0.10/")]
    public void The_address_must_be_absolute_and_https(string address)
    {
        var options = Valid();
        options.BaseAddress = new Uri(address, UriKind.RelativeOrAbsolute);

        var result = Check(options);

        Assert.True(result.Failed);
        Assert.Contains("Mailgate:BaseAddress", string.Join(" ", result.Failures!));
    }

    [Theory]
    [InlineData("http://localhost:5000/")]
    [InlineData("http://127.0.0.1:5000/")]
    [InlineData("http://[::1]:5000/")]
    [InlineData("http://mail.localhost/")]
    [InlineData("https://mail.example.test/mail")]
    public void Https_and_plain_http_to_localhost_are_allowed(string address)
    {
        var options = Valid();
        options.BaseAddress = new Uri(address);

        Assert.True(Check(options).Succeeded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_api_key_names_the_setting(string key)
    {
        var options = Valid();
        options.ApiKey = key;

        var result = Check(options);

        Assert.True(result.Failed);
        Assert.Contains("Mailgate:ApiKey", string.Join(" ", result.Failures!));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(11)]
    public void Retries_must_be_0_to_10(int retries)
    {
        var options = Valid();
        options.MaxRetries = retries;

        Assert.Contains("Mailgate:MaxRetries", string.Join(" ", Check(options).Failures!));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void The_timeout_and_retry_delay_must_be_positive(int seconds)
    {
        var timeout = Valid();
        timeout.Timeout = TimeSpan.FromSeconds(seconds);
        var delay = Valid();
        delay.RetryDelay = TimeSpan.FromSeconds(seconds);

        Assert.Contains("Mailgate:Timeout", string.Join(" ", Check(timeout).Failures!));
        Assert.Contains("Mailgate:RetryDelay", string.Join(" ", Check(delay).Failures!));
    }

    [Fact]
    public void Several_problems_are_all_reported()
    {
        var result = Check(new MailgateClientOptions { MaxRetries = 99 });

        Assert.True(result.Failures!.Count() >= 3);
    }
}
