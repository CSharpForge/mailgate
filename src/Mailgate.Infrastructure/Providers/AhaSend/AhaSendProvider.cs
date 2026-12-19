using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.AhaSend;

public sealed class AhaSendOptions
{
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The account id from AhaSend's account settings; it is part of the request path.</summary>
    public string AccountId { get; init; } = string.Empty;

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

        _http = http;
        _options = options;
    }

    public string Name => ProviderName;

    /// <summary>The account id goes into the path, so only letters, digits and hyphens are allowed (AHS-010).</summary>
    public static bool IsPlainId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 100 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        // PRV-018: a message carries its site's From address; without one nothing is sent.
        if (string.IsNullOrWhiteSpace(email.FromAddress))
        {
            return ProviderSupport.NoFromAddress;
        }

        // AHS-016: the conversation endpoint, the one that takes CC and BCC; each recipient gets its own copy and id.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"v2/accounts/{_options.AccountId}/messages/conversation")
        {
            Content = JsonContent.Create(
                new AhaSendRequest(
                    // PRV-018: the site's own From address.
                    new AhaSendAddress(email.FromAddress!, ProviderText.SafeName(email.FromName)),
                    Addresses(email, RecipientKind.To)!,
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo is null ? null : new AhaSendAddress(email.ReplyTo),
                    Addresses(email, RecipientKind.Cc),
                    Addresses(email, RecipientKind.Bcc),
                    email.Files.Count == 0 ? null : email.Files.Select(f => new AhaSendAttachment(Convert.ToBase64String(f.Content), f.ContentType, f.FileName, true)).ToArray()),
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

    /// <summary>
    /// AHS-004/005/017: one entry per recipient copy. Refused only when AhaSend refused every copy; otherwise sent, with each accepted
    /// recipient's own id, and the first one as the message's id.
    /// </summary>
    private SendResult Accepted(string body, OutgoingEmail email)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array &&
                data.GetArrayLength() > 0)
            {
                var items = data.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object).ToList();
                var accepted = items.Where(i => !string.Equals(WebhookSupport.Text(i, "status"), "error", StringComparison.OrdinalIgnoreCase)).ToList();
                if (items.Count > 0 && accepted.Count == 0)
                {
                    var item = items[0];
                    var error = item.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    return ProviderSupport.MessageRejected(Label, "recipient refused", ProviderSupport.Sanitise(error, email, _options.ApiKey));
                }

                var ids = new Dictionary<string, string>();
                foreach (var item in accepted)
                {
                    var address = item.TryGetProperty("recipient", out var r) && r.ValueKind == JsonValueKind.Object ? WebhookSupport.Text(r, "email") : null;
                    var id = WebhookSupport.Id(WebhookSupport.Text(item, "id"));
                    if (address is not null && id is not null)
                    {
                        ids.TryAdd(address.Trim().ToLowerInvariant(), id);
                    }
                }

                var first = accepted.Count > 0 ? WebhookSupport.Id(WebhookSupport.Text(accepted[0], "id")) : null;
                return SendResult.Sent(first) with { RecipientIds = ids.Count > 0 ? ids : null };
            }
        }
        catch (JsonException)
        {
            // A 2xx answer means accepted even when its body cannot be read.
        }

        return SendResult.Sent();
    }

    private static AhaSendAddress[]? Addresses(OutgoingEmail email, RecipientKind kind) =>
        email.AddressesOf(kind) is { Count: > 0 } list ? list.Select(a => new AhaSendAddress(a)).ToArray() : null;

    private sealed record AhaSendAddress(string Email, string? Name = null);

    private sealed record AhaSendRequest(
        AhaSendAddress From,
        AhaSendAddress[] To,
        string Subject,
        [property: JsonPropertyName("html_content")] string? HtmlContent,
        [property: JsonPropertyName("text_content")] string? TextContent,
        [property: JsonPropertyName("reply_to")] AhaSendAddress? ReplyTo,
        AhaSendAddress[]? Cc,
        AhaSendAddress[]? Bcc,
        AhaSendAttachment[]? Attachments);

    private sealed record AhaSendAttachment(
        string Data,
        [property: JsonPropertyName("content_type")] string ContentType,
        [property: JsonPropertyName("file_name")] string FileName,
        bool Base64);
}
