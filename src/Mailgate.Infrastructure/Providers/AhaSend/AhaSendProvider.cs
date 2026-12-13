using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.AhaSend;

public sealed class AhaSendOptions
{
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The account id from AhaSend's account settings; it is part of the request path.</summary>
    public string AccountId { get; init; } = string.Empty;

    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through AhaSend's API v2 and maps its answers to dispatcher outcomes. See docs/specs/ahasend.md.</summary>
public sealed class AhaSendProvider : IEmailProvider
{
    public const string ProviderName = "ahasend";

    private const string Label = "AhaSend";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly AhaSendOptions _options;

    public AhaSendProvider(HttpClient http, AhaSendOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The AhaSend API key is missing.", nameof(options));
        }

        if (!IsPlainId(options.AccountId))
        {
            throw new ArgumentException("The AhaSend account ID is missing or not valid (letters, digits and hyphens only).", nameof(options));
        }

        if (!EmailAddressRules.IsPlainAddress(options.SenderAddress))
        {
            throw new ArgumentException("The From address is missing or invalid.", nameof(options));
        }

        _http = http;
        _options = options;
    }

    public string Name => ProviderName;

    /// <summary>The account id goes into the path, so only letters, digits and hyphens are allowed (AHS-010).</summary>
    public static bool IsPlainId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 100 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"v2/accounts/{_options.AccountId}/messages")
        {
            Content = JsonContent.Create(
                new AhaSendRequest(
                    // PRV-018: the site's own From address when the message has one, else the shared one.
                    new AhaSendAddress(email.FromAddress ?? _options.SenderAddress, ProviderText.SafeName(email.FromName)),
                    [new AhaSendAddress(email.To)],
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo is null ? null : new AhaSendAddress(email.ReplyTo)),
                options: Json),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.ApiKey);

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

        if (status is >= 200 and < 300)
        {
            return Accepted(body, email);
        }

        var message = ProviderText.JsonText(body, "message");
        if (status == 402 || (status is >= 400 and < 500 && ProviderText.SpeaksOfQuota(message)))
        {
            return SendResult.QuotaExceeded("AhaSend reports the sending quota is used up.");
        }

        if (status == 429)
        {
            return SendResult.TransientFailure("AhaSend asked us to slow down (HTTP 429); retrying later.");
        }

        if (status is 401 or 403 or 404)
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

        return SendResult.TransientFailure($"Unexpected answer from AhaSend (HTTP {status}).");
    }

    /// <summary>AHS-004/005: the first message's id, unless AhaSend refused the recipient inside the 2xx answer.</summary>
    private SendResult Accepted(string body, OutgoingEmail email)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array &&
                data.GetArrayLength() > 0 &&
                data[0].ValueKind == JsonValueKind.Object)
            {
                var item = data[0];
                if (string.Equals(WebhookSupport.Text(item, "status"), "error", StringComparison.OrdinalIgnoreCase))
                {
                    var error = item.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    return ProviderSupport.MessageRejected(Label, "recipient refused", ProviderSupport.Sanitise(error, email, _options.ApiKey));
                }

                return SendResult.Sent(WebhookSupport.Id(WebhookSupport.Text(item, "id")));
            }
        }
        catch (JsonException)
        {
            // A 2xx answer means accepted even when its body cannot be read.
        }

        return SendResult.Sent();
    }

    private sealed record AhaSendAddress(string Email, string? Name = null);

    private sealed record AhaSendRequest(
        AhaSendAddress From,
        AhaSendAddress[] Recipients,
        string Subject,
        [property: JsonPropertyName("html_content")] string? HtmlContent,
        [property: JsonPropertyName("text_content")] string? TextContent,
        [property: JsonPropertyName("reply_to")] AhaSendAddress? ReplyTo);
}
