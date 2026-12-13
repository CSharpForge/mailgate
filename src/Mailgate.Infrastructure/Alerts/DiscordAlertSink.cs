using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Mailgate.Core.Alerts;
using Microsoft.Extensions.Logging;

namespace Mailgate.Infrastructure.Alerts;

/// <summary>Which URLs are Discord webhooks (alerts.md ALR-001).</summary>
public static class DiscordWebhook
{
    public const string SettingName = "Mailgate:Alerts:DiscordWebhookUrl";

    private static readonly string[] Hosts = ["discord.com", "discordapp.com", "ptb.discord.com", "canary.discord.com"];

    public static bool IsValid(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && Hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal)
        && uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 4
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.UserInfo);
}

/// <summary>
/// Posts alerts to a Discord webhook in the background (alerts.md ALR-006 to ALR-009): a bounded in-memory queue, one embed per post,
/// no mentions, throttled per subject, one retry after a 429, stopped for good after a 404. The webhook URL is never logged.
/// </summary>
public sealed class DiscordAlertSink : IAlertSink
{
    public const int Capacity = 100;
    public const int MaxTitle = 256;
    public const int MaxDescription = 4096;
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    private const int Red = 0xD9534F;
    private const int Amber = 0xF0AD4E;
    private const int Blue = 0x5B8DEF;

    private readonly HttpClient _http;
    private readonly Uri _webhook;
    private readonly TimeProvider _time;
    private readonly ILogger<DiscordAlertSink> _logger;
    private readonly AlertThrottle _throttle;
    private readonly Channel<Alert> _queue;
    private int _dropped;
    private bool _stopped;

    public DiscordAlertSink(HttpClient http, string webhookUrl, TimeProvider time, ILogger<DiscordAlertSink> logger, AlertThrottle? throttle = null)
    {
        if (!DiscordWebhook.IsValid(webhookUrl))
        {
            throw new ArgumentException($"{DiscordWebhook.SettingName} must be a Discord webhook URL (https://discord.com/api/webhooks/...).", nameof(webhookUrl));
        }

        // With DropWrite, TryWrite reports success even when the alert is dropped; the callback is what counts it (ALR-007).
        _queue = Channel.CreateBounded<Alert>(
            new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropWrite },
            _ => Interlocked.Increment(ref _dropped));
        _http = http;
        _webhook = new Uri(webhookUrl.Trim());
        _time = time;
        _logger = logger;
        _throttle = throttle ?? new AlertThrottle(time, AlertThrottle.DefaultWindow);
    }

    public bool Enabled => true;

    /// <summary>Alerts dropped because the queue was full (ALR-007).</summary>
    public int Dropped => Volatile.Read(ref _dropped);

    public void Raise(Alert alert) => _queue.Writer.TryWrite(alert);

    /// <summary>Posts queued alerts until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var alert in _queue.Reader.ReadAllAsync(ct))
            {
                await HandleAsync(alert, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Posts every alert queued so far (tests).</summary>
    public async Task DrainAsync(CancellationToken ct = default)
    {
        while (_queue.Reader.TryRead(out var alert))
        {
            await HandleAsync(alert, ct);
        }
    }

    private async Task HandleAsync(Alert alert, CancellationToken ct)
    {
        if (_stopped)
        {
            return;
        }

        var decision = alert.Kind == AlertKind.Test ? new AlertDecision(true, 0) : _throttle.Consider(alert.Subject);
        if (!decision.Post)
        {
            return;
        }

        try
        {
            await PostAsync(alert, decision.HeldBack, retry: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _logger.LogWarning("Could not post an alert to Discord ({Error}); it was dropped.", ex.GetType().Name);
        }
    }

    private async Task PostAsync(Alert alert, int heldBack, bool retry, CancellationToken ct)
    {
        var description = alert.Description + (heldBack > 0 ? $"\n\n({heldBack} more like this in the last hour were not posted.)" : string.Empty);
        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
        {
            description += $"\n\n({dropped} alerts were dropped because too many came at once.)";
        }

        var body = new
        {
            username = "mailgate",
            allowed_mentions = new { parse = Array.Empty<string>() },
            embeds = new[]
            {
                new
                {
                    title = Cut(alert.Title, MaxTitle),
                    description = Cut(description, MaxDescription),
                    color = alert.Kind switch
                    {
                        AlertKind.MessageFailed or AlertKind.AccountProblem or AlertKind.ProviderLeftOut => Red,
                        AlertKind.Test => Blue,
                        _ => Amber,
                    },
                    timestamp = _time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                },
            },
        };

        using var response = await _http.PostAsJsonAsync(_webhook, body, ct);
        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
        {
            return;
        }

        if (status == 404)
        {
            _stopped = true;
            _logger.LogWarning("Discord says the alert webhook does not exist (HTTP 404). Alerts are off until mailgate restarts; set a new {Setting}.", DiscordWebhook.SettingName);
            return;
        }

        if (status == 429 && retry)
        {
            var wait = await RetryAfterAsync(response, ct);
            await Task.Delay(wait, _time, ct);
            await PostAsync(alert, heldBack, retry: false, ct);
            return;
        }

        _logger.LogWarning("Discord refused an alert (HTTP {Status}); it was dropped.", status);
    }

    private static async Task<TimeSpan> RetryAfterAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("retry_after", out var value) && value.TryGetDouble(out var seconds) && seconds > 0)
            {
                var wait = TimeSpan.FromSeconds(seconds);
                return wait < MaxRetryAfter ? wait : MaxRetryAfter;
            }
        }
        catch (JsonException)
        {
        }

        return TimeSpan.FromSeconds(1);
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
