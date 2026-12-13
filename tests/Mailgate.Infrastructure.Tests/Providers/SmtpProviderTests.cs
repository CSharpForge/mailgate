using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Smtp;
using MimeKit;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>SMT-001 to SMT-011: the SMTP adapter, driven through a fake session that throws MailKit's own exception types.</summary>
public class SmtpProviderTests
{
    private const string Sender = "support@example.test";
    private const string UserName = "mailbox-user@example.test";
    private const string Password = "not-a-real-smtp-password";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test") =>
        new("user@example.test", "Site A", replyTo, "Secret subject", html, text, Sender);

    private static SmtpOptions Options(SmtpSecurity security = SmtpSecurity.StartTls) => new()
    {
        Host = "smtp.example.test", Port = 587, Security = security, UserName = UserName, Password = Password,
    };

    private static (SmtpProvider Provider, FakeSmtpSession Session) Create(Exception? failAt = null, string stage = "send", SmtpSecurity security = SmtpSecurity.StartTls)
    {
        var session = new FakeSmtpSession { Failure = failAt, FailingStage = stage };
        return (new SmtpProvider(() => session, Options(security)), session);
    }

    private static SmtpCommandException Reply(int code, string text, SmtpErrorCode error = SmtpErrorCode.MessageNotAccepted) =>
        new(error, (SmtpStatusCode)code, text);

    [Theory]
    [InlineData(SmtpSecurity.StartTls)]
    [InlineData(SmtpSecurity.SslOnConnect)]
    public async Task Connects_with_tls_authenticates_sends_and_quits(SmtpSecurity security)
    {
        var (provider, session) = Create(security: security);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.Sent, result.Outcome);
        Assert.Equal(["connect smtp.example.test:587 " + security, "auth " + UserName, "send", "quit"], session.Calls);
        Assert.Equal(Password, session.Password);
        Assert.True(session.Disposed);
    }

    [Fact]
    public void The_security_choices_map_to_tls_from_the_start_or_starttls_and_never_to_plain_text()
    {
        Assert.Equal(SecureSocketOptions.SslOnConnect, MailKitSmtpSession.ToMailKit(SmtpSecurity.SslOnConnect));
        Assert.Equal(SecureSocketOptions.StartTls, MailKitSmtpSession.ToMailKit(SmtpSecurity.StartTls));
        Assert.Equal(2, Enum.GetValues<SmtpSecurity>().Length);
    }

    [Fact]
    public async Task Builds_the_message_with_the_site_name_the_from_address_the_recipient_and_the_reply_to()
    {
        var (provider, session) = Create();

        var result = await provider.SendAsync(Email());

        var message = session.Sent!;
        var from = Assert.IsType<MailboxAddress>(Assert.Single(message.From));
        Assert.Equal(("Site A", Sender), (from.Name, from.Address));
        Assert.Equal("user@example.test", Assert.IsType<MailboxAddress>(Assert.Single(message.To)).Address);
        Assert.Equal("reply@example.test", Assert.IsType<MailboxAddress>(Assert.Single(message.ReplyTo)).Address);
        Assert.Equal("Secret subject", message.Subject);
        Assert.Equal("Hi", message.TextBody);
        Assert.Equal("<p>Hi</p>", message.HtmlBody);
        Assert.IsType<MultipartAlternative>(message.Body);
        Assert.False(string.IsNullOrEmpty(message.MessageId));
        Assert.Equal(Mailgate.Core.Delivery.ProviderMessageIds.Normalize(message.MessageId), result.ProviderMessageId);
    }

    [Fact]
    public async Task A_text_only_or_html_only_message_has_one_part_and_no_reply_to_when_none_is_set()
    {
        var (textProvider, textSession) = Create();
        var (htmlProvider, htmlSession) = Create();

        await textProvider.SendAsync(Email(html: null, replyTo: null));
        await htmlProvider.SendAsync(Email(text: null, replyTo: null));

        Assert.Equal("text/plain", textSession.Sent!.Body!.ContentType.MimeType);
        Assert.Empty(textSession.Sent.ReplyTo);
        Assert.Equal("text/html", htmlSession.Sent!.Body!.ContentType.MimeType);
    }

    [Theory]
    [InlineData(450, "4.7.0 Mail send limit exceeded")]
    [InlineData(452, "Too many messages, try later")]
    [InlineData(451, "Rate limit reached")]
    [InlineData(421, "Daily quota exceeded")]
    public async Task A_temporary_reply_about_a_limit_is_quota_exhausted(int code, string text)
    {
        var (provider, _) = Create(Reply(code, text));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.QuotaExceeded, result.Outcome);
    }

    [Theory]
    [InlineData(451, "Local error in processing")]
    [InlineData(421, "Service not available, closing channel")]
    [InlineData(450, "Mailbox busy")]
    public async Task Any_other_temporary_reply_is_a_temporary_failure(int code, string text)
    {
        var (provider, _) = Create(Reply(code, text));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains(code.ToString(), result.Detail);
    }

    [Fact]
    public async Task A_failed_sign_in_is_a_temporary_failure_about_the_account()
    {
        var (provider, session) = Create(new AuthenticationException("535 5.7.8 Authentication credentials invalid"), stage: "auth");

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("account", result.Detail);
        Assert.Contains("quit", session.Calls);
    }

    [Theory]
    [InlineData(550, "Requested action not taken: mailbox unavailable", SmtpErrorCode.RecipientNotAccepted)]
    [InlineData(553, "Sender address rejected", SmtpErrorCode.SenderNotAccepted)]
    [InlineData(554, "Message rejected as spam", SmtpErrorCode.MessageNotAccepted)]
    public async Task A_permanent_reply_fails_the_message_naming_the_code(int code, string text, SmtpErrorCode error)
    {
        var (provider, _) = Create(Reply(code, text, error));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains(code.ToString(), result.Detail);
    }

    [Fact]
    public async Task An_authentication_reply_code_is_treated_like_a_failed_sign_in()
    {
        var (provider, _) = Create(Reply(535, "Authentication failed"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("account", result.Detail);
    }

    public static TheoryData<Exception, string> ConnectionProblems() => new()
    {
        { new SocketException((int)SocketError.ConnectionRefused), "connect" },
        { new IOException("connection reset"), "send" },
        { new TimeoutException(), "connect" },
        { new SslHandshakeException("certificate not trusted"), "connect" },
        { new SmtpProtocolException("unexpected reply"), "send" },
        { new ServiceNotConnectedException(), "send" },
        { new OperationCanceledException(), "send" },
    };

    [Theory]
    [MemberData(nameof(ConnectionProblems))]
    public async Task Connection_tls_protocol_and_timeout_problems_are_temporary_and_the_session_is_closed(Exception problem, string stage)
    {
        var (provider, session) = Create(problem, stage);

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task A_cancellation_the_caller_asked_for_propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (provider, _) = Create(new OperationCanceledException(cts.Token), stage: "connect");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SendAsync(Email(), cts.Token));
    }

    [Fact]
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_user_name_or_password()
    {
        var echo = $"5.1.1 <user@example.test> rejected; reply@example.test; Secret subject; Hi; {UserName}; {Password}";
        var (provider, _) = Create(Reply(550, echo, SmtpErrorCode.RecipientNotAccepted));

        var result = await provider.SendAsync(Email(html: "<p>Hi</p>", text: "Hi"));

        foreach (var hidden in new[] { "user@example.test", "reply@example.test", "Secret subject", UserName, Password })
        {
            Assert.DoesNotContain(hidden, result.Detail);
        }
    }

    [Theory]
    [InlineData("", 587, UserName, Password, "host")]
    [InlineData("smtp example", 587, UserName, Password, "host")]
    [InlineData("smtp.example.test", 0, UserName, Password, "port")]
    [InlineData("smtp.example.test", 65536, UserName, Password, "port")]
    [InlineData("smtp.example.test", 587, "", Password, "user name")]
    [InlineData("smtp.example.test", 587, UserName, "", "password")]
    public void Refuses_to_be_built_with_a_missing_or_invalid_value(string host, int port, string user, string password, string named)
    {
        var options = new SmtpOptions { Host = host, Port = port, Security = SmtpSecurity.SslOnConnect, UserName = user, Password = password };

        var error = Assert.Throws<ArgumentException>(() => new SmtpProvider(() => new FakeSmtpSession(), options));

        Assert.Contains(named, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Password, error.Message);
    }

    /// <summary>Records what the adapter asked for and fails at one stage on request.</summary>
    private sealed class FakeSmtpSession : ISmtpSession
    {
        public Exception? Failure { get; init; }

        public string FailingStage { get; init; } = "send";

        public List<string> Calls { get; } = [];

        public string? Password { get; private set; }

        public MimeMessage? Sent { get; private set; }

        public bool Disposed { get; private set; }

        public Task ConnectAsync(string host, int port, SmtpSecurity security, CancellationToken ct)
        {
            Calls.Add($"connect {host}:{port} {security}");
            return Maybe("connect");
        }

        public Task AuthenticateAsync(string userName, string password, CancellationToken ct)
        {
            Calls.Add("auth " + userName);
            Password = password;
            return Maybe("auth");
        }

        public Task SendAsync(MimeMessage message, CancellationToken ct)
        {
            Calls.Add("send");
            Sent = message;
            return Maybe("send");
        }

        public Task DisconnectAsync(CancellationToken ct)
        {
            Calls.Add("quit");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        private Task Maybe(string stage) => Failure is not null && stage == FailingStage ? Task.FromException(Failure) : Task.CompletedTask;
    }


    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, session) = Create();

        await provider.SendAsync(Email() with { FromAddress = Own });

        var from = Assert.IsType<MailboxAddress>(Assert.Single(session.Sent!.From));
        Assert.Equal(("Site A", Own), (from.Name, from.Address));
        Assert.EndsWith("@own-domain.test", session.Sent.MessageId);
    }

    [Fact]
    public async Task A_message_without_a_from_address_fails_permanently_without_connecting()
    {
        var (provider, session) = Create();

        var result = await provider.SendAsync(Email() with { FromAddress = null });

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("no From address", result.Detail);
        Assert.Null(session.Sent);
    }
}
