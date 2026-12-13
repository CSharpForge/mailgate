using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.Maileroo;

public sealed class MailerooOptions
{
    public string ApiKey { get; init; } = string.Empty;

    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through Maileroo's Email API v2 and maps its answers to dispatcher outcomes. See docs/specs/maileroo.md.</summary>
public sealed class MailerooProvider : IEmailProvider
{
    public const string ProviderName = "maileroo";

    private const string Label = "Maileroo";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly MailerooOptions _options;

    public MailerooProvider(HttpClient http, MailerooOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Maileroo sending key is missing.", nameof(options));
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
        using var request = new HttpRequestMessage(HttpMethod.Post, "emails")
        {
            Content = JsonContent.Create(
                new MailerooRequest(
                    // PRV-018: the site's own From address when the message has one, else the shared one.
                    new MailerooAddress(email.FromAddress ?? _options.SenderAddress, ProviderText.SafeName(email.FromName)),
                    [new MailerooAddress(email.To)],
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo is null ? null : new MailerooAddress(email.ReplyTo),
                    Tracking: false),
                options: Json),
        };
        request.Headers.Add("X-Api-Key", _options.ApiKey);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct);
        var (success, message, referenceId) = Read(body);

        if (status is >= 200 and < 300)
        {
            return success == false
                ? SendResult.TransientFailure("Maileroo did not queue the message: " + ProviderSupport.Sanitise(message, email, _options.ApiKey))
                : SendResult.Sent(WebhookSupport.Id(referenceId));
        }

        if (status == 402 || (status is >= 400 and < 500 && ProviderText.SpeaksOfQuota(message)))
        {
            return SendResult.QuotaExceeded("Maileroo reports the sending quota is used up.");
        }

        if (status == 429)
        {
            return SendResult.TransientFailure("Maileroo asked us to slow down (HTTP 429); retrying later.");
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
            return ProviderSupport.MessageRejected(Label, "HTTP " + status, ProviderSupport.Sanitise(message, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Maileroo (HTTP {status}).");
    }

    private static (bool? Success, string? Message, string? ReferenceId) Read(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null);
            }

            bool? success = root.TryGetProperty("success", out var s) && s.ValueKind is JsonValueKind.True or JsonValueKind.False ? s.GetBoolean() : null;
            var reference = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? WebhookSupport.Text(data, "reference_id") : null;
            return (success, WebhookSupport.Text(root, "message"), reference);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private sealed record MailerooAddress(
        string Address,
        [property: JsonPropertyName("display_name")] string? DisplayName = null);

    private sealed record MailerooRequest(
        MailerooAddress From,
        MailerooAddress[] To,
        string Subject,
        string? Html,
        string? Plain,
        [property: JsonPropertyName("reply_to")] MailerooAddress? ReplyTo,
        bool Tracking);
}
