using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Alerts;
using Mailgate.Infrastructure.Alerts;
using Mailgate.Infrastructure.Tests.Providers;
using Microsoft.Extensions.Logging;

namespace Mailgate.Infrastructure.Tests.Alerts;

/// <summary>ALR-008, ALR-009, ALR-011: posting to a Discord webhook, through a fake HTTP handler.</summary>
public class DiscordAlertSenderTests
{
    private const string Url = "https://discord.com/api/webhooks/123456789/not-a-real-webhook-token";

    private readonly ListLogger _logs = new();

    private static HttpResponseMessage Reply(HttpStatusCode status, string body = "") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private (DiscordAlertSender Sender, FakeHttpHandler Handler) Create(Func<HttpResponseMessage> reply)
    {
        var handler = new FakeHttpHandler((_, _) => reply());
        return (new DiscordAlertSender(new HttpClient(handler), Url, TimeProvider.System, _logs), handler);
    }

    private static Alert Failed() => new(AlertKind.MessageFailed, "failed:site-a:brevo", "Mail failed for site-a", "A message from site **site-a** failed.");

    [Fact]
    public async Task An_alert_is_one_embed_without_mentions_posted_to_the_webhook()
    {
        var (sender, handler) = Create(() => Reply(HttpStatusCode.NoContent));

        var outcome = await sender.PostAsync(Failed(), "(2 more like this in the last hour were not posted.)");

        Assert.Equal(AlertPostOutcome.Posted, outcome);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(Url, request.RequestUri!.ToString());
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var root = body.RootElement;
        Assert.Equal("mailgate", root.GetProperty("username").GetString());
        Assert.Equal(0, root.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        var embed = Assert.Single(root.GetProperty("embeds").EnumerateArray());
        Assert.Equal("Mail failed for site-a", embed.GetProperty("title").GetString());
        Assert.Contains("2 more like this", embed.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Long_text_is_cut_to_discords_limits()
    {
        var (sender, handler) = Create(() => Reply(HttpStatusCode.NoContent));

        await sender.PostAsync(new Alert(AlertKind.AccountProblem, "account:x", new string('t', 400), new string('d', 5000)), null);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var embed = body.RootElement.GetProperty("embeds")[0];
        Assert.Equal(DiscordAlertSender.MaxTitle, embed.GetProperty("title").GetString()!.Length);
        Assert.Equal(DiscordAlertSender.MaxDescription, embed.GetProperty("description").GetString()!.Length);
    }

    [Fact]
    public async Task A_429_is_retried_once_after_retry_after()
    {
        var replies = new Queue<HttpResponseMessage>([Reply(HttpStatusCode.TooManyRequests, """{"message":"You are being rate limited.","retry_after":0.01,"global":false}"""), Reply(HttpStatusCode.NoContent)]);
        var (sender, handler) = Create(() => replies.Dequeue());

        Assert.Equal(AlertPostOutcome.Posted, await sender.PostAsync(Failed(), null));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task A_404_is_gone_with_a_warning_that_holds_no_url()
    {
        var (sender, _) = Create(() => Reply(HttpStatusCode.NotFound, """{"message":"Unknown Webhook","code":10015}"""));

        Assert.Equal(AlertPostOutcome.Gone, await sender.PostAsync(Failed(), null));
        Assert.Contains("404", Assert.Single(_logs.Lines));
        Assert.DoesNotContain("not-a-real-webhook-token", string.Join('\n', _logs.Lines));
    }

    [Fact]
    public async Task Another_error_or_a_network_failure_fails_and_is_logged_without_the_url()
    {
        var (refused, _) = Create(() => Reply(HttpStatusCode.BadRequest, """{"message":"Invalid Form Body"}"""));
        var (down, _) = Create(() => throw new HttpRequestException("down " + Url));

        Assert.Equal(AlertPostOutcome.Failed, await refused.PostAsync(Failed(), null));
        Assert.Equal(AlertPostOutcome.Failed, await down.PostAsync(Failed(), null));
        Assert.Equal(2, _logs.Lines.Count);
        Assert.DoesNotContain("not-a-real-webhook-token", string.Join('\n', _logs.Lines));
    }

    [Fact]
    public async Task Cancellation_by_the_caller_propagates()
    {
        var (sender, _) = Create(() => throw new TaskCanceledException());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.PostAsync(Failed(), null, cts.Token));
    }

    [Theory]
    [InlineData(Url, true)]
    [InlineData("https://discordapp.com/api/webhooks/1/token", true)]
    [InlineData("https://canary.discord.com/api/webhooks/1/token", true)]
    [InlineData("http://discord.com/api/webhooks/1/token", false)]
    [InlineData("https://discord.com.evil.test/api/webhooks/1/token", false)]
    [InlineData("https://discord.com/api/channels/1/messages", false)]
    [InlineData("https://discord.com/api/webhooks/1", false)]
    [InlineData("https://user:pw@discord.com/api/webhooks/1/token", false)]
    [InlineData("not a url", false)]
    public void The_discord_channel_type_accepts_only_discord_webhook_urls(string url, bool valid)
    {
        var type = new DiscordAlertChannelType(() => new HttpClient(), TimeProvider.System, LoggerFactory.Create(_ => { }));

        Assert.Equal(valid, type.Validate(url) is null);
        Assert.Equal(valid, DiscordWebhook.IsValid(url));
        if (!valid)
        {
            Assert.DoesNotContain("token", type.Validate(url)!);
        }
    }

    private sealed class ListLogger : ILogger<DiscordAlertSender>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
