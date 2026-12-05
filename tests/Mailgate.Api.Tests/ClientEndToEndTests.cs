using Mailgate.Client;
using Mailgate.Client.Identity;
using Mailgate.Core.Queue;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mailgate.Api.Tests;

/// <summary>The .NET client talking to the real mailgate API (in memory), as a site would.</summary>
public class ClientEndToEndTests : IDisposable
{
    private readonly MailgateFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private MailgateClient ClientFor(string key = MailgateFactory.KeyA, HttpMessageHandler? handler = null, int maxRetries = 2)
    {
        _ = _factory.Server; // start the host
        var http = new HttpClient(handler ?? _factory.Server.CreateHandler());
        return new MailgateClient(
            http,
            new MailgateClientOptions
            {
                BaseAddress = new Uri("http://localhost/"),
                ApiKey = key,
                MaxRetries = maxRetries,
                RetryDelay = TimeSpan.FromMilliseconds(1),
            });
    }

    private static MailgateMessage Message(string to = "user@example.test") => new(to, "Hello", "<p>Hi</p>", "Hi");

    [Fact]
    public async Task A_message_is_accepted_queued_for_the_site_and_its_status_can_be_read()
    {
        var client = ClientFor();

        var result = await client.SendAsync(Message());

        var accepted = Assert.IsType<MailgateSendResult.Accepted>(result);
        Assert.False(accepted.Replayed);
        var queued = Assert.Single(_factory.Queue.Messages);
        Assert.Equal(accepted.Id, queued.Id);
        Assert.Equal("site-a", queued.SiteId);
        var status = await client.GetStatusAsync(accepted.Id);
        Assert.Equal("Queued", status?.Status);
        Assert.Null(status?.Delivery);
    }

    [Fact]
    public async Task An_invalid_message_comes_back_as_invalid_with_the_fields()
    {
        var result = await ClientFor().SendAsync(Message(to: "not-an-address"));

        var invalid = Assert.IsType<MailgateSendResult.Invalid>(result);
        Assert.Contains("to", invalid.Errors.Keys);
        Assert.Empty(_factory.Queue.Messages);
    }

    [Fact]
    public async Task A_suppressed_recipient_comes_back_as_suppressed_with_the_reason()
    {
        await _factory.Suppressions.AddAsync("user@example.test", Mailgate.Core.Suppression.SuppressionReason.Complaint, "resend", DateTimeOffset.UtcNow);

        var result = await ClientFor().SendAsync(Message());

        Assert.Equal(new MailgateSendResult.Suppressed("Complaint"), result);
    }

    [Fact]
    public async Task A_wrong_key_throws_unauthorized()
    {
        var error = await Assert.ThrowsAsync<MailgateException>(() => ClientFor("not-the-right-key").SendAsync(Message()));

        Assert.Equal(MailgateErrorKind.Unauthorized, error.Kind);
    }

    [Fact]
    public async Task A_message_that_does_not_exist_or_belongs_to_another_site_has_no_status()
    {
        var accepted = (MailgateSendResult.Accepted)await ClientFor().SendAsync(Message());

        Assert.Null(await ClientFor().GetStatusAsync(Guid.NewGuid()));
        Assert.Null(await ClientFor(MailgateFactory.KeyB).GetStatusAsync(accepted.Id));
    }

    [Fact]
    public async Task A_lost_answer_is_retried_safely_and_the_message_is_queued_once()
    {
        var handler = new LoseFirstAnswerHandler(_factory);
        var client = ClientFor(handler: handler);

        var result = await client.SendAsync(Message());

        var accepted = Assert.IsType<MailgateSendResult.Accepted>(result);
        Assert.True(accepted.Replayed);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(accepted.Id, Assert.Single(_factory.Queue.Messages).Id);
    }

    [Fact]
    public async Task The_identity_sender_puts_the_message_into_the_real_queue()
    {
        IEmailSender sender = new MailgateEmailSender(ClientFor(), NullLogger<MailgateEmailSender>.Instance);

        await sender.SendEmailAsync("user@example.test", "Confirm your email", "<p>Hello</p>");

        var queued = Assert.Single(_factory.Queue.Messages);
        Assert.Equal("user@example.test", queued.Email.To);
        Assert.Equal("Confirm your email", queued.Email.Subject);
        Assert.Equal("<p>Hello</p>", queued.Email.HtmlBody);
        Assert.Equal("Site A", queued.Email.FromName);
    }

    /// <summary>Lets the first request reach the server, then fails as if the answer never came back.</summary>
    private sealed class LoseFirstAnswerHandler(MailgateFactory factory) : DelegatingHandler(factory.Server.CreateHandler())
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = await base.SendAsync(request, cancellationToken);
            if (Calls == 1)
            {
                response.Dispose();
                throw new HttpRequestException("the connection was lost before the answer arrived");
            }

            return response;
        }
    }
}
