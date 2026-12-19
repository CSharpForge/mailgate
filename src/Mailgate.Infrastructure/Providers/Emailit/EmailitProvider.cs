using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.Emailit;

public sealed class EmailitOptions
{
    public string ApiKey { get; init; } = string.Empty;
}

/// <summary>Sends through Emailit's email API (v2) and maps its answers to dispatcher outcomes. See docs/specs/emailit.md.</summary>
public sealed class EmailitProvider : IEmailProvider
{
    public const string ProviderName = "emailit";

    private const string Label = "Emailit";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly EmailitOptions _options;

    public EmailitProvider(HttpClient http, EmailitOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Emailit API key is missing.", nameof(options));
        }

        _http = http;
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

        // EIT-001, EIT-015
        using var request = new HttpRequestMessage(HttpMethod.Post, "v2/emails")
        {
            Content = JsonContent.Create(
                new EmailitRequest(
                    From(email),
                    [.. email.AddressesOf(RecipientKind.To)],
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo,
                    email.AddressesOf(RecipientKind.Cc) is { Count: > 0 } cc ? [.. cc] : null,
                    email.AddressesOf(RecipientKind.Bcc) is { Count: > 0 } bcc ? [.. bcc] : null,
                    email.Files.Count == 0 ? null : email.Files.Select(f => new EmailitAttachment(f.FileName, Convert.ToBase64String(f.Content), f.ContentType)).ToArray(),
                    Tracking: false),
                options: Json),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.ApiKey);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    /// <summary>EIT-002: "Name &lt;address&gt;" with the name reduced to safe characters; the bare address when nothing is left.</summary>
    private static string From(OutgoingEmail email) =>
        ProviderText.SafeName(email.FromName) is { } name ? $"{name} <{email.FromAddress}>" : email.FromAddress!;

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct);

        if (status is >= 200 and < 300)
        {
            return Accepted(body);
        }

        var error = ProviderText.JsonText(body, "error");
        var message = ProviderText.JsonText(body, "message");

        // EIT-004: no credits left, or the daily limit is used up.
        if (status == 402 || (status == 429 && (NamesQuota(error) || NamesQuota(message))))
        {
            return SendResult.QuotaExceeded("Emailit reports the daily limit or the credits are used up.");
        }

        if (status == 429)
        {
            return SendResult.TransientFailure("Emailit asked us to slow down (HTTP 429); retrying later.");
        }

        // EIT-006: key, scope, workspace or an unverified sending domain: the owner's to fix.
        if (status is 401 or 403 || (status == 422 && string.Equals(error?.Trim(), "Domain not verified", StringComparison.OrdinalIgnoreCase)))
        {
            return ProviderSupport.KeyOrAccountProblem(Label, error is { Length: > 0 } ? $"HTTP {status}, {ProviderSupport.Sanitise(error, email, _options.ApiKey)}" : "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status) || status == 409)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            var reason = string.Join(": ", new[] { error, message }.Where(t => !string.IsNullOrWhiteSpace(t)));
            return ProviderSupport.MessageRejected(Label, "HTTP " + status, ProviderSupport.Sanitise(reason, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Emailit (HTTP {status}).");
    }

    /// <summary>
    /// EIT-004: the daily limit, a quota or credits. Narrower than <see cref="ProviderText.SpeaksOfQuota"/>, because Emailit's per-second
    /// answer says "Rate limit exceeded", which is not a used-up quota (EIT-005).
    /// </summary>
    private static bool NamesQuota(string? text) =>
        text is not null && (text.Contains("daily", StringComparison.OrdinalIgnoreCase) || text.Contains("quota", StringComparison.OrdinalIgnoreCase) || text.Contains("credit", StringComparison.OrdinalIgnoreCase));

    /// <summary>EIT-003: the first recipient's id, and each recipient's own id from <c>ids</c>.</summary>
    private static SendResult Accepted(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var ids = new Dictionary<string, string>();
                if (doc.RootElement.TryGetProperty("ids", out var map) && map.ValueKind == JsonValueKind.Object)
                {
                    foreach (var entry in map.EnumerateObject())
                    {
                        if (entry.Value.ValueKind == JsonValueKind.String && WebhookSupport.Id(entry.Value.GetString()) is { } id && entry.Name.Trim().Length > 0)
                        {
                            ids.TryAdd(entry.Name.Trim().ToLowerInvariant(), id);
                        }
                    }
                }

                return SendResult.Sent(WebhookSupport.Id(WebhookSupport.Text(doc.RootElement, "id"))) with { RecipientIds = ids.Count > 0 ? ids : null };
            }
        }
        catch (JsonException)
        {
            // A 2xx answer means accepted even when its body cannot be read.
        }

        return SendResult.Sent();
    }

    private sealed record EmailitRequest(
        string From,
        string[] To,
        string Subject,
        string? Html,
        string? Text,
        [property: JsonPropertyName("reply_to")] string? ReplyTo,
        string[]? Cc,
        string[]? Bcc,
        EmailitAttachment[]? Attachments,
        bool Tracking);

    private sealed record EmailitAttachment(
        string Filename,
        string Content,
        [property: JsonPropertyName("content_type")] string ContentType);
}
