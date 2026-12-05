using Mailgate.Client.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;

namespace Mailgate.Client.Tests;

public class MailgateEmailSenderTests
{
    private readonly FakeMailgateClient _client = new();
    private readonly CapturingLogger<MailgateEmailSender> _log = new();
    private readonly CapturingLogger<MailgateEmailSender<IdentityUser>> _genericLog = new();

    private IEmailSender Sender() => new MailgateEmailSender(_client, _log);

    private IEmailSender<IdentityUser> GenericSender() => new MailgateEmailSender<IdentityUser>(_client, _genericLog);

    [Fact]
    public async Task Sends_an_html_message_to_the_address_through_the_client()
    {
        await Sender().SendEmailAsync("user@example.test", "Confirm your email", "<p>Hello</p>");

        var sent = Assert.Single(_client.Sent);
        Assert.Equal("user@example.test", sent.To);
        Assert.Equal("Confirm your email", sent.Subject);
        Assert.Equal("<p>Hello</p>", sent.HtmlBody);
        Assert.Null(sent.TextBody);
    }

    [Fact]
    public async Task A_suppressed_address_does_not_throw_and_the_warning_does_not_name_it()
    {
        _client.Result = new MailgateSendResult.Suppressed("HardBounce");

        await Sender().SendEmailAsync("user@example.test", "Subject", "<p>Hello</p>");

        var warning = Assert.Single(_log.Warnings);
        Assert.DoesNotContain("user@example.test", warning);
        Assert.Contains("HardBounce", warning);
    }

    [Fact]
    public async Task An_invalid_message_throws_rejected_naming_the_fields_but_not_their_values()
    {
        _client.Result = new MailgateSendResult.Invalid(new Dictionary<string, string[]>
        {
            ["to"] = ["Must be one email address."],
            ["subject"] = ["Required."],
        });

        var error = await Assert.ThrowsAsync<MailgateException>(() => Sender().SendEmailAsync("bad address", "", "<p>x</p>"));

        Assert.Equal(MailgateErrorKind.Rejected, error.Kind);
        Assert.Contains("to", error.Message);
        Assert.Contains("subject", error.Message);
        Assert.DoesNotContain("bad address", error.Message);
    }

    [Fact]
    public async Task Errors_from_the_client_reach_the_caller_unchanged()
    {
        var original = new MailgateException(MailgateErrorKind.Unavailable, 503, "mailgate is down");
        _client.Throws = original;

        var error = await Assert.ThrowsAsync<MailgateException>(() => Sender().SendEmailAsync("user@example.test", "Subject", "<p>x</p>"));

        Assert.Same(original, error);
    }

    [Fact]
    public async Task The_confirmation_link_is_sent_html_encoded_to_the_users_address()
    {
        await GenericSender().SendConfirmationLinkAsync(new IdentityUser(), "user@example.test", "https://site.test/confirm?userId=1&code=a<b>");

        var sent = Assert.Single(_client.Sent);
        Assert.Equal("user@example.test", sent.To);
        Assert.Contains("onfirm", sent.Subject);
        Assert.Contains("https://site.test/confirm?userId=1&amp;code=a&lt;b&gt;", sent.HtmlBody);
        Assert.DoesNotContain("a<b>", sent.HtmlBody);
    }

    [Fact]
    public async Task The_reset_link_and_the_reset_code_are_sent_in_the_message()
    {
        await GenericSender().SendPasswordResetLinkAsync(new IdentityUser(), "user@example.test", "https://site.test/reset?code=abc");
        await GenericSender().SendPasswordResetCodeAsync(new IdentityUser(), "user@example.test", "CODE-123");

        Assert.Equal(2, _client.Sent.Count);
        Assert.Contains("eset", _client.Sent[0].Subject);
        Assert.Contains("https://site.test/reset?code=abc", _client.Sent[0].HtmlBody);
        Assert.Contains("eset", _client.Sent[1].Subject);
        Assert.Contains("CODE-123", _client.Sent[1].HtmlBody);
    }

    [Fact]
    public async Task The_generic_sender_treats_suppression_and_errors_like_the_plain_one()
    {
        _client.Result = new MailgateSendResult.Suppressed("Complaint");
        await GenericSender().SendPasswordResetCodeAsync(new IdentityUser(), "user@example.test", "CODE");
        Assert.Single(_genericLog.Warnings);

        _client.Result = new MailgateSendResult.Invalid(new Dictionary<string, string[]> { ["to"] = ["x"] });
        await Assert.ThrowsAsync<MailgateException>(() => GenericSender().SendPasswordResetCodeAsync(new IdentityUser(), "bad", "CODE"));
    }
}
