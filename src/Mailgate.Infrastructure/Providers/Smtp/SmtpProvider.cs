using System.Net.Sockets;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using MimeKit;
using MimeKit.Utils;
using SendResult = Mailgate.Core.Queue.SendResult;

namespace Mailgate.Infrastructure.Providers.Smtp;

/// <summary>How the connection is encrypted. There is deliberately no plain-text choice (SMT-001).</summary>
public enum SmtpSecurity
{
    /// <summary>TLS from the start, usually port 465.</summary>
    SslOnConnect,

    /// <summary>Plain connection upgraded with STARTTLS before anything else, usually port 587.</summary>
    StartTls,
}

public sealed class SmtpOptions
{
    public string Host { get; init; } = string.Empty;

    public int Port { get; init; }

    public SmtpSecurity Security { get; init; }

    public string UserName { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

}

/// <summary>One SMTP conversation. The real one is <see cref="MailKitSmtpSession"/>; tests use a fake.</summary>
public interface ISmtpSession : IAsyncDisposable
{
    Task ConnectAsync(string host, int port, SmtpSecurity security, CancellationToken ct);

    Task AuthenticateAsync(string userName, string password, CancellationToken ct);

    Task SendAsync(MimeMessage message, CancellationToken ct);

    /// <summary>Ends the conversation politely (QUIT).</summary>
    Task DisconnectAsync(CancellationToken ct);
}

/// <summary>The MailKit SMTP client behind <see cref="ISmtpSession"/>: TLS required, certificates validated, 30-second timeout.</summary>
public sealed class MailKitSmtpSession : ISmtpSession
{
    public const int TimeoutMilliseconds = 30_000;

    private readonly SmtpClient _client = new() { Timeout = TimeoutMilliseconds };

    public static SecureSocketOptions ToMailKit(SmtpSecurity security) => security switch
    {
        SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        _ => throw new ArgumentOutOfRangeException(nameof(security)),
    };

    public Task ConnectAsync(string host, int port, SmtpSecurity security, CancellationToken ct) =>
        _client.ConnectAsync(host, port, ToMailKit(security), ct);

    public Task AuthenticateAsync(string userName, string password, CancellationToken ct) =>
        _client.AuthenticateAsync(userName, password, ct);

    public Task SendAsync(MimeMessage message, CancellationToken ct) => _client.SendAsync(message, ct);

    public Task DisconnectAsync(CancellationToken ct) => _client.IsConnected ? _client.DisconnectAsync(quit: true, ct) : Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Sends through any SMTP server with TLS and maps its replies to dispatcher outcomes. See docs/specs/smtp.md.</summary>
public sealed partial class SmtpProvider : IEmailProvider
{
    public const string ProviderName = "smtp";

    private const string Label = "The SMTP server";

    private readonly Func<ISmtpSession> _sessions;
    private readonly SmtpOptions _options;

    public SmtpProvider(Func<ISmtpSession> sessions, SmtpOptions options)
    {
        if (!IsPlainHostName(options.Host))
        {
            throw new ArgumentException("The SMTP host is missing or not a plain host name (for example smtp.example.com).", nameof(options));
        }

        if (options.Port is < 1 or > 65535)
        {
            throw new ArgumentException("The SMTP port must be a number from 1 to 65535 (usually 465 or 587).", nameof(options));
        }

        if (!Enum.IsDefined(options.Security))
        {
            throw new ArgumentException("The SMTP security must be SSL/TLS or STARTTLS.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.UserName))
        {
            throw new ArgumentException("The SMTP user name is missing.", nameof(options));
        }

        if (string.IsNullOrEmpty(options.Password))
        {
            throw new ArgumentException("The SMTP password is missing.", nameof(options));
        }

        _sessions = sessions;
        _options = options;
    }

    public string Name => ProviderName;

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        // PRV-018: a message carries its site's From address; without one nothing is sent.
        if (string.IsNullOrWhiteSpace(email.FromAddress))
        {
            return ProviderSupport.NoFromAddress;
        }

        var message = Build(email);
        var session = _sessions();
        var connected = false;
        try
        {
            await session.ConnectAsync(_options.Host, _options.Port, _options.Security, ct);
            connected = true;
            await session.AuthenticateAsync(_options.UserName, _options.Password, ct);
            await session.SendAsync(message, ct);
            return SendResult.Sent(message.MessageId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AuthenticationException)
        {
            return AccountProblem("sign-in failed");
        }
        catch (SmtpCommandException ex)
        {
            return Classify(ex, email);
        }
        catch (SslHandshakeException)
        {
            return SendResult.TransientFailure($"{Label} could not set up TLS (certificate or protocol problem).");
        }
        catch (SmtpProtocolException)
        {
            return SendResult.TransientFailure($"{Label} broke the SMTP protocol.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or ServiceNotConnectedException or OperationCanceledException)
        {
            return SendResult.TransientFailure($"Could not reach {Label.ToLowerInvariant()} (network error or timeout).");
        }
        finally
        {
            await CloseAsync(session, connected);
        }
    }

    /// <summary>
    /// SMT-013: connects, signs in and disconnects, sending nothing. A refused sign-in is a refused password; anything else that fails
    /// (network, TLS, protocol) proves nothing about the password.
    /// </summary>
    public async Task<KeyCheck> CheckSignInAsync(CancellationToken ct = default)
    {
        var session = _sessions();
        var connected = false;
        try
        {
            await session.ConnectAsync(_options.Host, _options.Port, _options.Security, ct);
            connected = true;
            await session.AuthenticateAsync(_options.UserName, _options.Password, ct);
            return KeyCheck.Works;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AuthenticationException)
        {
            return KeyCheck.Refused("Password", $"{Label} refused the user name or password.");
        }
        catch (Exception ex) when (ex is SmtpCommandException or SslHandshakeException or SmtpProtocolException or IOException or SocketException or TimeoutException or ServiceNotConnectedException or OperationCanceledException)
        {
            return KeyCheck.Unreachable($"Could not sign in to {Label.ToLowerInvariant()} to check (connection, TLS or protocol problem).");
        }
        finally
        {
            await CloseAsync(session, connected);
        }
    }

    private SendResult Classify(SmtpCommandException ex, OutgoingEmail email)
    {
        var code = (int)ex.StatusCode;
        if (code is 530 or 534 or 535 or 454)
        {
            return AccountProblem("reply " + code);
        }

        if (code is >= 400 and < 500)
        {
            return LimitWords().IsMatch(ex.Message)
                ? SendResult.QuotaExceeded($"{Label} reports its sending limit is reached (reply {code}).")
                : SendResult.TransientFailure($"{Label} answered {code} (temporary).");
        }

        return ProviderSupport.MessageRejected(
            "the SMTP server", "reply " + code, ProviderSupport.Sanitise(ex.Message, email, _options.UserName, _options.Password));
    }

    private static SendResult AccountProblem(string what) =>
        SendResult.TransientFailure(
            $"{Label} refused the account ({what}): check the user name and password, and that the mailbox may send as the From address.") with { NeedsOwner = true };

    /// <summary>QUIT when connected, then release the connection; a failure here must not change the outcome (SMT-011).</summary>
    private static async Task CloseAsync(ISmtpSession session, bool connected)
    {
        try
        {
            if (connected)
            {
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await session.DisconnectAsync(quit.Token);
            }
        }
        catch (Exception)
        {
            // The message's outcome is already decided; a failed QUIT changes nothing.
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private MimeMessage Build(OutgoingEmail email)
    {
        var message = new MimeMessage();
        // PRV-018: the site's own From address when the message has one, else the shared one.
        var from = email.FromAddress!;
        message.From.Add(new MailboxAddress(email.FromName, from));
        message.To.Add(MailboxAddress.Parse(email.To));
        if (email.ReplyTo is not null)
        {
            message.ReplyTo.Add(MailboxAddress.Parse(email.ReplyTo));
        }

        message.Subject = email.Subject;
        message.MessageId = MimeUtils.GenerateMessageId(from[(from.LastIndexOf('@') + 1)..]);
        message.Body = new BodyBuilder { TextBody = email.TextBody, HtmlBody = email.HtmlBody }.ToMessageBody();
        return message;
    }

    private static bool IsPlainHostName(string host) =>
        !string.IsNullOrWhiteSpace(host)
        && host.Length <= 253
        && host.Split('.').All(label => label.Length is > 0 and <= 63 && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && label[0] != '-' && label[^1] != '-');

    [GeneratedRegex(@"\b(limit|limits|quota|rate|too many)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LimitWords();
}
