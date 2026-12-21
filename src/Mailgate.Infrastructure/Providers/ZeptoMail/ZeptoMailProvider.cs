using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.ZeptoMail;

public sealed class ZeptoMailOptions
{
    /// <summary>The Mail Agent's Send Mail token, with or without ZeptoMail's <c>Zoho-enczapikey</c> prefix (ZPM-013).</summary>
    public string Token { get; init; } = string.Empty;
}

/// <summary>Sends through ZeptoMail's email API (Zoho CPaaS, v1.1) and maps its answers to dispatcher outcomes. See docs/specs/zeptomail.md.</summary>
public sealed class ZeptoMailProvider : IEmailProvider
{
    public const string ProviderName = "zeptomail";

    private const string Label = "ZeptoMail";
    private const string Scheme = "Zoho-enczapikey";

    /// <summary>ZPM-004: credits expired or used up, the limit before review, the daily limit.</summary>
    private static readonly HashSet<string> QuotaCodes = new(StringComparer.OrdinalIgnoreCase) { "LE_101", "LE_102", "SM_133", "SMI_115" };

    /// <summary>ZPM-005: wrong token, unverified sender domain, unreviewed or blocked account, sending IP not allowed.</summary>
    private static readonly HashSet<string> OwnerCodes = new(StringComparer.OrdinalIgnoreCase) { "SERR_157", "SM_111", "SM_128", "AE_101", "SERR_156" };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly string _token;

    public ZeptoMailProvider(HttpClient http, ZeptoMailOptions options)
    {
        var token = options.Token?.Trim() ?? string.Empty;
        if (token.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            token = token[Scheme.Length..].Trim();
        }

        if (token.Length == 0)
        {
            throw new ArgumentException("The ZeptoMail Send Mail token is missing.", nameof(options));
        }

        _http = http;
        _token = token;
    }

    public string Name => ProviderName;

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        // PRV-018: a message carries its site's From address; without one nothing is sent.
        if (string.IsNullOrWhiteSpace(email.FromAddress))
        {
            return ProviderSupport.NoFromAddress;
        }

        // ZPM-001, ZPM-002, ZPM-012
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1.1/email")
        {
            Content = JsonContent.Create(
                new ZeptoMailRequest(
                    new Sender(email.FromAddress!, ProviderText.SafeName(email.FromName)),
                    Recipients(email, RecipientKind.To)!,
                    Recipients(email, RecipientKind.Cc),
                    Recipients(email, RecipientKind.Bcc),
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    string.IsNullOrWhiteSpace(email.ReplyTo) ? null : [new Mailbox(email.ReplyTo)],
                    email.Files.Count == 0 ? null : email.Files.Select(f => new Attachment(f.FileName, f.ContentType, Convert.ToBase64String(f.Content))).ToArray(),
                    TrackOpens: false,
                    TrackClicks: false),
                options: Json),
        };
        request.Headers.TryAddWithoutValidation("Authorization", $"{Scheme} {_token}");

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    private static EmailAddressEntry[]? Recipients(OutgoingEmail email, RecipientKind kind) =>
        email.AddressesOf(kind) is { Count: > 0 } addresses ? [.. addresses.Select(a => new EmailAddressEntry(new Mailbox(a)))] : null;

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct);

        // ZPM-003
        if (status is >= 200 and < 300)
        {
            return SendResult.Sent(ProviderText.JsonText(body, "request_id"));
        }

        var error = ZeptoMailError.Read(body);

        // ZPM-004: codes first, whatever the status.
        if (error.Codes.Any(QuotaCodes.Contains))
        {
            return SendResult.QuotaExceeded("ZeptoMail reports its credits or daily limit are used up.");
        }

        // ZPM-005
        if (status is 401 or 403 || error.Codes.Any(OwnerCodes.Contains))
        {
            return ProviderSupport.KeyOrAccountProblem(Label, Describe(status, error, email));
        }

        // ZPM-007
        if (ProviderSupport.IsServerSide(status) || status == 429)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        // ZPM-006
        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(Label, "HTTP " + status, ProviderSupport.Sanitise(error.Summary, email, _token));
        }

        return SendResult.TransientFailure($"Unexpected answer from ZeptoMail (HTTP {status}).");
    }

    private string Describe(int status, ZeptoMailError error, OutgoingEmail email) =>
        error.Summary.Length > 0 ? $"HTTP {status}, {ProviderSupport.Sanitise(error.Summary, email, _token)}" : "HTTP " + status;

    private sealed record ZeptoMailRequest(
        Sender From,
        EmailAddressEntry[] To,
        EmailAddressEntry[]? Cc,
        EmailAddressEntry[]? Bcc,
        string Subject,
        [property: JsonPropertyName("htmlbody")] string? HtmlBody,
        [property: JsonPropertyName("textbody")] string? TextBody,
        [property: JsonPropertyName("reply_to")] Mailbox[]? ReplyTo,
        Attachment[]? Attachments,
        [property: JsonPropertyName("track_opens")] bool TrackOpens,
        [property: JsonPropertyName("track_clicks")] bool TrackClicks);

    private sealed record Sender(string Address, string? Name);

    private sealed record Mailbox(string Address);

    private sealed record EmailAddressEntry([property: JsonPropertyName("email_address")] Mailbox EmailAddress);

    private sealed record Attachment(
        string Name,
        [property: JsonPropertyName("mime_type")] string MimeType,
        string Content);
}

/// <summary>
/// The codes and text of a ZeptoMail error, from either shape its documentation shows:
/// <c>{"error":{"code","message","details":[{"code","message","target"}]}}</c> or <c>{"data":{"error_code","message"},"message"}</c>.
/// </summary>
internal sealed record ZeptoMailError(IReadOnlyList<string> Codes, string Summary)
{
    public static ZeptoMailError Read(string body)
    {
        var codes = new List<string>();
        var texts = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    Add(codes, WebhookSupport.Text(error, "code"));
                    if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var detail in details.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object))
                        {
                            Add(codes, WebhookSupport.Text(detail, "code"));
                            Add(texts, WebhookSupport.Text(detail, "message"));
                        }
                    }

                    Add(texts, WebhookSupport.Text(error, "message"));
                }

                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    Add(codes, WebhookSupport.Text(data, "error_code"));
                    Add(codes, WebhookSupport.Text(data, "code"));
                    Add(texts, WebhookSupport.Text(data, "message"));
                }
            }
        }
        catch (JsonException)
        {
            // An unreadable error is described by its status alone.
        }

        var summary = string.Join(": ", new[] { string.Join(" ", codes), string.Join("; ", texts) }.Where(t => t.Length > 0));
        return new ZeptoMailError(codes, summary);
    }

    private static void Add(List<string> list, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text) && !list.Contains(text.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            list.Add(text.Trim());
        }
    }
}
