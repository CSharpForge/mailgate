using System.Net.Http.Json;
using System.Text.Json;
using Mailgate.Core.Alerts;
using Microsoft.Extensions.Logging;

namespace Mailgate.Infrastructure.Alerts;

/// <summary>Which URLs are Discord webhooks (alerts.md ALR-001, ALR-011).</summary>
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

/// <summary>The Discord webhook channel type: its form field, its check, and its sender.</summary>
public sealed class DiscordAlertChannelType(Func<HttpClient> http, TimeProvider time, ILoggerFactory logs) : IAlertChannelType
{
    public const string Name = "discord";

    public string Type => Name;

    public string DisplayName => "Discord webhook";

    public string TargetLabel => "Webhook URL";

    public string TargetHint => "Discord: channel settings, Integrations, Webhooks, New Webhook, Copy Webhook URL. It is a secret: anyone with it can post to the channel.";

    public string? Validate(string target) =>
        DiscordWebhook.IsValid(target) ? null : "Must be a Discord webhook URL, such as https://discord.com/api/webhooks/….";

    public IAlertSender CreateSender(string target) =>
        new DiscordAlertSender(http(), target, time, logs.CreateLogger<DiscordAlertSender>());
}

/// <summary>
/// Posts one alert to a Discord webhook (ALR-008, ALR-009): one embed, no mentions, one retry after a 429, Gone after a 404. The webhook URL
/// is never logged.
/// </summary>
public sealed class DiscordAlertSender : IAlertSender
{
    public const int MaxTitle = 256;
    public const int MaxDescription = 4096;
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    private const int Red = 0xD9534F;
    private const int Amber = 0xF0AD4E;
    private const int Blue = 0x5B8DEF;

    private readonly HttpClient _http;
    private readonly Uri _webhook;
    private readonly TimeProvider _time;
    private readonly ILogger<DiscordAlertSender> _logger;

    public DiscordAlertSender(HttpClient http, string webhookUrl, TimeProvider time, ILogger<DiscordAlertSender> logger)
    {
        if (!DiscordWebhook.IsValid(webhookUrl))
        {
            throw new ArgumentException("The Discord webhook URL is not valid.", nameof(webhookUrl));
        }

        _http = http;
        _webhook = new Uri(webhookUrl.Trim());
        _time = time;
        _logger = logger;
    }

    public async Task<AlertPostOutcome> PostAsync(Alert alert, string? note, CancellationToken ct = default)
    {
        try
        {
            return await PostAsync(alert, note, retry: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _logger.LogWarning("Could not post an alert to Discord ({Error}); it was dropped.", ex.GetType().Name);
            return AlertPostOutcome.Failed;
        }
    }

    private async Task<AlertPostOutcome> PostAsync(Alert alert, string? note, bool retry, CancellationToken ct)
    {
        var description = note is null ? alert.Description : alert.Description + "\n\n" + note;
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
            return AlertPostOutcome.Posted;
        }

        if (status == 404)
        {
            _logger.LogWarning("Discord says an alert webhook does not exist (HTTP 404). That channel is skipped until it is edited on the Alerts page.");
            return AlertPostOutcome.Gone;
        }

        if (status == 429 && retry)
        {
            await Task.Delay(await RetryAfterAsync(response, ct), _time, ct);
            return await PostAsync(alert, note, retry: false, ct);
        }

        _logger.LogWarning("Discord refused an alert (HTTP {Status}); it was dropped.", status);
        return AlertPostOutcome.Failed;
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
