using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.Sweego;

public sealed class SweegoOptions
{
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The From address on a domain verified in Sweego.</summary>
    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through Sweego's email API and maps its answers to dispatcher outcomes. See docs/specs/sweego.md.</summary>
public sealed class SweegoProvider : IEmailProvider
{
    public const string ProviderName = "sweego";

    private const string Label = "Sweego";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>SWG-005: a quota, a credit, or a sending limit that is reached or exceeded (not "limited to 5 headers").</summary>
    private static readonly Regex AboutQuota = new(
        @"quota|credit|limit\s+(?:is\s+|has\s+been\s+)?(?:reached|exceeded)|(?:daily|monthly|sending)\s+limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private readonly HttpClient _http;
    private readonly SweegoOptions _options;

    public SweegoProvider(HttpClient http, SweegoOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Sweego API key is missing.", nameof(options));
        }

        if (!EmailAddressRules.IsPlainAddress(options.SenderAddress))
        {
            throw new ArgumentException("The From address is missing or invalid.", nameof(options));
        }

        _http = http;
        _options = options;
    }

    public string Name => ProviderName;

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "send")
        {
            Content = JsonContent.Create(
                new SweegoRequest(
                    "email",
                    "sweego",
                    [new SweegoAddress(email.To)],
                    // PRV-018: the site's own From address when the message has one, else the shared one.
                    new SweegoAddress(email.FromAddress ?? _options.SenderAddress, SafeName(email.FromName)),
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo is null ? null : new SweegoAddress(email.ReplyTo),
                    TrackingOpen: false),
                options: Json),
        };
        request.Headers.Add("Api-Key", _options.ApiKey);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    /// <summary>The display name reduced to safe characters (SWG-002); null when nothing is left.</summary>
    private static string? SafeName(string name)
    {
        var safe = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '\'' or '&')
            {
                safe.Append(c);
            }
        }

        var text = safe.ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var text = await response.Content.ReadAsStringAsync(ct);

        if (status is >= 200 and < 300)
        {
            return SendResult.Sent(MessageId(text, email.To));
        }

        var detail = ErrorText(text);
        var aboutQuota = detail is not null && AboutQuota.IsMatch(detail);

        if (status == 402 || (status is >= 400 and < 500 && aboutQuota))
        {
            return SendResult.QuotaExceeded("Sweego reports the sending quota or credit is used up.");
        }

        if (status == 429)
        {
            return SendResult.TransientFailure("Sweego asked us to slow down (HTTP 429); retrying later.");
        }

        if (status is 401 or 403)
        {
            return ProviderSupport.KeyOrAccountProblem(Label, "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status) || status == 409)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(Label, "HTTP " + status, ProviderSupport.Sanitise(detail, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Sweego (HTTP {status}).");
    }

    /// <summary>SWG-004: the recipient's swg_uid, else any swg_uid, else the transaction id.</summary>
    private static string? MessageId(string body, string recipient)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("swg_uids", out var uids))
            {
                if (uids.ValueKind == JsonValueKind.Object)
                {
                    string? first = null;
                    foreach (var entry in uids.EnumerateObject())
                    {
                        if (entry.Value.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        if (string.Equals(entry.Name, recipient, StringComparison.OrdinalIgnoreCase))
                        {
                            return WebhookSupport.Id(entry.Value.GetString());
                        }

                        first ??= entry.Value.GetString();
                    }

                    if (!string.IsNullOrWhiteSpace(first))
                    {
                        return WebhookSupport.Id(first);
                    }
                }
                else if (uids.ValueKind == JsonValueKind.Array)
                {
                    var item = uids.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.String);
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        return WebhookSupport.Id(item.GetString());
                    }
                }
            }

            return WebhookSupport.Id(WebhookSupport.NullIfBlank(WebhookSupport.Text(root, "transaction_id")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>SWG-008: `detail` as text, the `msg` of each entry of a `detail` list, else `message`.</summary>
    private static string? ErrorText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("detail", out var detail))
            {
                if (detail.ValueKind == JsonValueKind.String)
                {
                    return detail.GetString();
                }

                if (detail.ValueKind == JsonValueKind.Array)
                {
                    var messages = detail.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.Object)
                        .Select(e => WebhookSupport.Text(e, "msg"))
                        .OfType<string>()
                        .ToList();
                    if (messages.Count > 0)
                    {
                        return string.Join("; ", messages);
                    }
                }
            }

            return WebhookSupport.Text(root, "message");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record SweegoAddress(string Email, string? Name = null);

    private sealed record SweegoRequest(
        string Channel,
        string Provider,
        SweegoAddress[] Recipients,
        SweegoAddress From,
        string Subject,
        [property: JsonPropertyName("message-html")] string? MessageHtml,
        [property: JsonPropertyName("message-txt")] string? MessageTxt,
        [property: JsonPropertyName("reply-to")] SweegoAddress? ReplyTo,
        [property: JsonPropertyName("tracking_open")] bool TrackingOpen);
}
