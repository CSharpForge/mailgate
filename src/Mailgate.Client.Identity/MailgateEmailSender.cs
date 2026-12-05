using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.Logging;

namespace Mailgate.Client.Identity;

/// <summary>Sends ASP.NET Core Identity's emails (confirmation, password reset) through mailgate. See docs/specs/client-identity.md.</summary>
public sealed class MailgateEmailSender(IMailgateClient client, ILogger<MailgateEmailSender> logger) : IEmailSender
{
    public Task SendEmailAsync(string email, string subject, string htmlMessage) =>
        IdentityMail.SendAsync(client, logger, new MailgateMessage(email, subject, htmlMessage));
}

/// <summary>The newer Identity interface: Identity writes the links and codes, this sends them with plain English texts.</summary>
public sealed class MailgateEmailSender<TUser>(IMailgateClient client, ILogger<MailgateEmailSender<TUser>> logger) : IEmailSender<TUser>
    where TUser : class
{
    public Task SendConfirmationLinkAsync(TUser user, string email, string confirmationLink) =>
        IdentityMail.SendAsync(
            client,
            logger,
            new MailgateMessage(email, "Confirm your email", $"<p>Please confirm your account by <a href=\"{WebUtility.HtmlEncode(confirmationLink)}\">clicking here</a>.</p>"));

    public Task SendPasswordResetLinkAsync(TUser user, string email, string resetLink) =>
        IdentityMail.SendAsync(
            client,
            logger,
            new MailgateMessage(email, "Reset your password", $"<p>Please reset your password by <a href=\"{WebUtility.HtmlEncode(resetLink)}\">clicking here</a>.</p>"));

    public Task SendPasswordResetCodeAsync(TUser user, string email, string resetCode) =>
        IdentityMail.SendAsync(
            client,
            logger,
            new MailgateMessage(email, "Reset your password", $"<p>Please reset your password using the following code: {WebUtility.HtmlEncode(resetCode)}</p>"));
}

internal static class IdentityMail
{
    public static async Task SendAsync(IMailgateClient client, ILogger logger, MailgateMessage message)
    {
        switch (await client.SendAsync(message))
        {
            case MailgateSendResult.Suppressed suppressed:
                // Do not fail or reveal anything: account flows carry on as if the email had been sent.
                logger.LogWarning("A recipient is suppressed in mailgate ({Reason}); the message was not sent.", suppressed.Reason);
                break;

            case MailgateSendResult.Invalid invalid:
                throw new MailgateException(
                    MailgateErrorKind.Rejected,
                    400,
                    $"mailgate rejected the message; invalid field(s): {string.Join(", ", invalid.Errors.Keys)}.");
        }
    }
}
