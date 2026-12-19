using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.Maileroo;

public sealed class MailerooOptions
{
    public string ApiKey { get; init; } = string.Empty;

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

        using var request = new HttpRequestMessage(HttpMethod.Post, "emails")
        {
            Content = JsonContent.Create(
                new MailerooRequest(
                    // PRV-018: the site's own From address. MLR-015: to, cc and bcc as address lists, files as base64.
                    new MailerooAddress(email.FromAddress!, ProviderText.SafeName(email.FromName)),
                    Addresses(email, RecipientKind.To)!,
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo is null ? null : new MailerooAddress(email.ReplyTo),
                    Tracking: false,
                    Cc: Addresses(email, RecipientKind.Cc),
                    Bcc: Addresses(email, RecipientKind.Bcc),
                    Attachments: email.Files.Count == 0 ? null : email.Files.Select(f => new MailerooAttachment(f.FileName, Convert.ToBase64String(f.Content), f.ContentType)).ToArray()),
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
        bool Tracking,
        MailerooAddress[]? Cc = null,
        MailerooAddress[]? Bcc = null,
        MailerooAttachment[]? Attachments = null);

    private sealed record MailerooAttachment(
        [property: JsonPropertyName("file_name")] string FileName,
        string Content,
        [property: JsonPropertyName("content_type")] string ContentType);

    private static MailerooAddress[]? Addresses(OutgoingEmail email, RecipientKind kind) =>
        email.AddressesOf(kind) is { Count: > 0 } list ? list.Select(a => new MailerooAddress(a)).ToArray() : null;
}
