using System.Net;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Alerts;
using Mailgate.Infrastructure.Alerts;
using Mailgate.Infrastructure.Tests.Providers;
using Microsoft.Extensions.Logging;

namespace Mailgate.Infrastructure.Tests.Alerts;

/// <summary>ALR-006 to ALR-009: posting to Discord, through a fake HTTP handler.</summary>
public class DiscordAlertSinkTests
{
    private const string Url = "https://discord.com/api/webhooks/123456789/not-a-real-webhook-token";

    private readonly SettableTime _time = new(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
    private readonly ListLogger _logs = new();

    private static HttpResponseMessage Reply(HttpStatusCode status, string body = "") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private (DiscordAlertSink Sink, FakeHttpHandler Handler) Create(Func<HttpResponseMessage> reply)
    {
        var handler = new FakeHttpHandler((_, _) => reply());
        return (new DiscordAlertSink(new HttpClient(handler), Url, _time, _logs), handler);
    }

    private static Alert Failed(string site = "site-a") =>
        new(AlertKind.MessageFailed, $"failed:{site}:brevo", "Mail failed for " + site, "A message from site **" + site + "** failed.");

    [Fact]
    public async Task An_alert_is_one_embed_without_mentions_posted_to_the_webhook()
    {
        var (sink, handler) = Create(() => Reply(HttpStatusCode.NoContent));

        sink.Raise(Failed());
        await sink.DrainAsync();

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(Url, request.RequestUri!.ToString());
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var root = body.RootElement;
        Assert.Equal("mailgate", root.GetProperty("username").GetString());
        Assert.Equal(0, root.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        var embed = Assert.Single(root.GetProperty("embeds").EnumerateArray());
        Assert.Equal("Mail failed for site-a", embed.GetProperty("title").GetString());
        Assert.Contains("failed", embed.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Long_text_is_cut_to_discords_limits()
    {
        var (sink, handler) = Create(() => Reply(HttpStatusCode.NoContent));

        sink.Raise(new Alert(AlertKind.AccountProblem, "account:x", new string('t', 400), new string('d', 5000)));
        await sink.DrainAsync();

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var embed = body.RootElement.GetProperty("embeds")[0];
        Assert.Equal(DiscordAlertSink.MaxTitle, embed.GetProperty("title").GetString()!.Length);
        Assert.Equal(DiscordAlertSink.MaxDescription, embed.GetProperty("description").GetString()!.Length);
    }

    [Fact]
    public async Task Repeats_within_the_hour_are_held_back_and_counted_on_the_next_post()
    {
        var (sink, handler) = Create(() => Reply(HttpStatusCode.NoContent));

        sink.Raise(Failed());
        sink.Raise(Failed());
        sink.Raise(Failed());
        await sink.DrainAsync();
        _time.Set(_time.GetUtcNow().AddHours(1));
        sink.Raise(Failed());
        await sink.DrainAsync();

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("2 more like this", handler.Bodies[1]);
    }

    [Fact]
    public async Task A_test_alert_is_never_held_back()
    {
        var (sink, handler) = Create(() => Reply(HttpStatusCode.NoContent));

        sink.Raise(new Alert(AlertKind.Test, "test", "Test", "Test"));
        sink.Raise(new Alert(AlertKind.Test, "test", "Test", "Test"));
        await sink.DrainAsync();

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task A_full_queue_drops_new_alerts_and_says_so_on_the_next_post()
    {
        var (sink, handler) = Create(() => Reply(HttpStatusCode.NoContent));

        for (var i = 0; i < DiscordAlertSink.Capacity + 3; i++)
        {
            sink.Raise(Failed("site-" + i));
        }

        Assert.Equal(3, sink.Dropped);
        await sink.DrainAsync();
        Assert.Equal(DiscordAlertSink.Capacity, handler.Requests.Count);
        Assert.Contains("3 alerts were dropped", handler.Bodies[0]);
    }

    [Fact]
    public async Task A_429_is_retried_once_after_retry_after()
    {
        var replies = new Queue<HttpResponseMessage>([Reply(HttpStatusCode.TooManyRequests, """{"message":"You are being rate limited.","retry_after":0.01,"global":false}"""), Reply(HttpStatusCode.NoContent)]);
        var (sink, handler) = Create(() => replies.Dequeue());
        var realTime = new DiscordAlertSink(new HttpClient(handler), Url, TimeProvider.System, _logs);

        realTime.Raise(Failed());
        await realTime.DrainAsync();

        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task A_404_stops_all_posting_with_one_warning_and_no_url_in_the_log()
    {
        var (sink, handler) = Create(() => Reply(HttpStatusCode.NotFound, """{"message":"Unknown Webhook","code":10015}"""));

        sink.Raise(Failed("a"));
        sink.Raise(Failed("b"));
        await sink.DrainAsync();

        Assert.Single(handler.Requests);
        Assert.Contains("404", Assert.Single(_logs.Lines));
        Assert.DoesNotContain("not-a-real-webhook-token", string.Join('\n', _logs.Lines));
    }

    [Fact]
    public async Task Another_error_or_a_network_failure_is_logged_without_the_url_and_dropped()
    {
        var (sink, _) = Create(() => Reply(HttpStatusCode.BadRequest, """{"message":"Invalid Form Body"}"""));
        var (down, _) = Create(() => throw new HttpRequestException("down " + Url));

        sink.Raise(Failed());
        down.Raise(Failed());
        await sink.DrainAsync();
        await down.DrainAsync();

        Assert.Equal(2, _logs.Lines.Count);
        Assert.Contains("400", _logs.Lines[0]);
        Assert.DoesNotContain("not-a-real-webhook-token", string.Join('\n', _logs.Lines));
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
    public void Only_discord_webhook_urls_are_accepted(string url, bool valid)
    {
        Assert.Equal(valid, DiscordWebhook.IsValid(url));
        if (!valid)
        {
            var error = Assert.Throws<ArgumentException>(() => new DiscordAlertSink(new HttpClient(), url, _time, _logs));
            Assert.Contains(DiscordWebhook.SettingName, error.Message);
            Assert.DoesNotContain("token", error.Message.Replace(DiscordWebhook.SettingName, string.Empty, StringComparison.Ordinal));
        }
    }

    private sealed class SettableTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Set(DateTimeOffset value) => _now = value;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class ListLogger : ILogger<DiscordAlertSink>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
