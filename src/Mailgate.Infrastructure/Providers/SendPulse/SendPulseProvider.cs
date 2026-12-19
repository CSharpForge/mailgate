using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.SendPulse;

public sealed class SendPulseOptions
{
    /// <summary>A SendPulse API key (SMTP, Generate API key), sent as a bearer token.</summary>
    public string ApiKey { get; init; } = string.Empty;
}

/// <summary>Sends through SendPulse's SMTP service API and maps its answers to dispatcher outcomes. See docs/specs/sendpulse.md.</summary>
public sealed class SendPulseProvider : IEmailProvider
{
    public const string ProviderName = "sendpulse";

    private const string Label = "SendPulse";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly SendPulseOptions _options;

    public SendPulseProvider(HttpClient http, SendPulseOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The SendPulse API key is missing.", nameof(options));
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

        var text = string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody;
        var html = string.IsNullOrEmpty(email.HtmlBody) ? HtmlFromText(text ?? string.Empty) : email.HtmlBody;

        using var request = new HttpRequestMessage(HttpMethod.Post, "smtp/emails")
        {
            Content = JsonContent.Create(
                new SendPulseRequest(new SendPulseEmail(
                    // SPL-001, SPL-002: the site's own From address; SendPulse requires a name.
                    new SendPulseAddress(email.FromAddress!, ProviderText.SafeName(email.FromName) ?? email.FromAddress!),
                    Addresses(email, RecipientKind.To)!,
                    email.Subject,
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(html)),
                    text,
                    // SPL-003: without a text part SendPulse makes one.
                    text is null ? true : null,
                    email.ReplyTo is null ? null : new SendPulseAddress(email.ReplyTo),
                    Addresses(email, RecipientKind.Cc),
                    Addresses(email, RecipientKind.Bcc),
                    Files(email))),
                options: Json),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    /// <summary>SPL-003: SendPulse requires HTML, so a text-only message gets its text, HTML-encoded, with each line break a &lt;br&gt;.</summary>
    private static string HtmlFromText(string text) =>
        string.Join("<br>", text.ReplaceLineEndings("\n").Split('\n').Select(WebUtility.HtmlEncode));

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct);

        if (status is >= 200 and < 300)
        {
            return Accepted(body);
        }

        var message = ProviderText.JsonText(body, "message");

        // SPL-005: SendPulse answers 422 for a used-up quota and for a limited account; "Message size limit exceeded" is about this
        // one message (SPL-008), not the quota.
        if (status is >= 400 and < 500 && !Says(message, "size limit") &&
            (ProviderText.SpeaksOfQuota(message) || Says(message, "currently limited") || Says(message, "bandwidth exceeded")))
        {
            return SendResult.QuotaExceeded("SendPulse reports the sending quota is used up or sending is limited for now.");
        }

        if (status == 429)
        {
            return SendResult.TransientFailure("SendPulse asked us to slow down (HTTP 429); retrying later.");
        }

        // SPL-007: the key, the account or the sender address is the owner's to fix.
        if (status is 401 or 403 || (status is >= 400 and < 500 && (Says(message, "Sender is not valid") || Says(message, "No such SMTP user"))))
        {
            return ProviderSupport.KeyOrAccountProblem(Label, "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status))
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(Label, "HTTP " + status, ProviderSupport.Sanitise(message, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from SendPulse (HTTP {status}).");
    }

    /// <summary>SPL-004: sent only when SendPulse says <c>result</c> true; its <c>id</c> is the message's id.</summary>
    private static SendResult Accepted(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.True)
            {
                return SendResult.Sent(WebhookSupport.Id(WebhookSupport.Text(root, "id")));
            }
        }
        catch (JsonException)
        {
            // Falls through: an answer that does not say it was accepted is not trusted.
        }

        return SendResult.TransientFailure("SendPulse answered without saying the message was accepted; retrying later.");
    }

    private static bool Says(string? message, string words) =>
        message is not null && message.Contains(words, StringComparison.OrdinalIgnoreCase);

    private static SendPulseAddress[]? Addresses(OutgoingEmail email, RecipientKind kind) =>
        email.AddressesOf(kind) is { Count: > 0 } list ? list.Select(a => new SendPulseAddress(a)).ToArray() : null;

    /// <summary>SPL-014: file name to base64 content; a name already used gets " (2)", " (3)" … before its extension.</summary>
    private static Dictionary<string, string>? Files(OutgoingEmail email)
    {
        if (email.Files.Count == 0)
        {
            return null;
        }

        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in email.Files)
        {
            var name = file.FileName;
            var stem = Path.GetFileNameWithoutExtension(file.FileName);
            var extension = Path.GetExtension(file.FileName);
            for (var n = 2; files.ContainsKey(name); n++)
            {
                name = $"{stem} ({n}){extension}";
            }

            files[name] = Convert.ToBase64String(file.Content);
        }

        return files;
    }

    private sealed record SendPulseAddress(string Email, string? Name = null);

    private sealed record SendPulseRequest(SendPulseEmail Email);

    private sealed record SendPulseEmail(
        SendPulseAddress From,
        SendPulseAddress[] To,
        string Subject,
        string Html,
        string? Text,
        [property: JsonPropertyName("auto_plain_text")] bool? AutoPlainText,
        [property: JsonPropertyName("reply_to")] SendPulseAddress? ReplyTo,
        SendPulseAddress[]? Cc,
        SendPulseAddress[]? Bcc,
        [property: JsonPropertyName("attachments_binary")] Dictionary<string, string>? AttachmentsBinary);
}
