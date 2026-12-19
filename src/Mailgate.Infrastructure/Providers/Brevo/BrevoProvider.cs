using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.Brevo;

public sealed class BrevoOptions
{
    public string ApiKey { get; init; } = string.Empty;

}

/// <summary>Sends through Brevo's transactional email API and maps its answers to dispatcher outcomes. See docs/specs/brevo.md.</summary>
public sealed class BrevoProvider : IEmailProvider
{
    public const string ProviderName = "brevo";

    private const string Label = "Brevo";
    private const int MaxNameLength = 70;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly HashSet<string> CreditCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "not_enough_credits", "Insufficient credits",
    };

    private static readonly HashSet<string> KeyOrAccountCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "unauthorized", "api-key not found", "Authentication failed", "permission_denied", "account_under_validation",
    };

    private readonly HttpClient _http;
    private readonly BrevoOptions _options;

    public BrevoProvider(HttpClient http, BrevoOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Brevo API key is missing.", nameof(options));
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

        using var request = new HttpRequestMessage(HttpMethod.Post, "smtp/email")
        {
            Content = JsonContent.Create(ToRequest(email), options: Json),
        };
        request.Headers.Add("api-key", _options.ApiKey);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    private BrevoRequest ToRequest(OutgoingEmail email)
    {
        var name = email.FromName.Length > MaxNameLength ? email.FromName[..MaxNameLength] : email.FromName;

        // Brevo documents htmlContent as required when no template is used, so text-only mail gets an HTML twin.
        var html = email.HtmlBody ?? (email.TextBody is null ? null : TextToHtml(email.TextBody));

        // BRV-016: to, cc and bcc as address lists, files as base64 with their name (Brevo takes no content type).
        return new BrevoRequest(
            new BrevoAddress(email.FromAddress!, name),
            Addresses(email, RecipientKind.To)!,
            email.Subject,
            html,
            email.TextBody,
            email.ReplyTo is null ? null : new BrevoAddress(email.ReplyTo, null),
            Addresses(email, RecipientKind.Cc),
            Addresses(email, RecipientKind.Bcc),
            email.Files.Count == 0 ? null : email.Files.Select(f => new BrevoAttachment(Convert.ToBase64String(f.Content), f.FileName)).ToArray());
    }

    private static BrevoAddress[]? Addresses(OutgoingEmail email, RecipientKind kind) =>
        email.AddressesOf(kind) is { Count: > 0 } list ? list.Select(a => new BrevoAddress(a, null)).ToArray() : null;

    private static string TextToHtml(string text) =>
        "<p>" + WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br>") + "</p>";

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is 201 or 202)
        {
            var sent = await ProviderSupport.TryReadJsonAsync<BrevoSent>(response, Json, ct);
            return SendResult.Sent(sent?.MessageId ?? sent?.MessageIds?.FirstOrDefault());
        }

        var (code, message) = await ReadErrorAsync(response, ct);

        if (status == 429 || (code is not null && CreditCodes.Contains(code)))
        {
            return SendResult.QuotaExceeded("Brevo reports the sending limit or credits are used up.");
        }

        if (status is 401 or 403 || (code is not null && KeyOrAccountCodes.Contains(code)))
        {
            return ProviderSupport.KeyOrAccountProblem(Label, code ?? "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status))
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(
                Label, code ?? "HTTP " + status, ProviderSupport.Sanitise(message, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Brevo (HTTP {status}).");
    }

    private static async Task<(string? Code, string? Message)> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var error = await ProviderSupport.TryReadJsonAsync<BrevoError>(response, Json, ct);
        return (error?.Code, error?.Message);
    }

    private sealed record BrevoAddress(string Email, string? Name);

    private sealed record BrevoRequest(
        BrevoAddress Sender,
        BrevoAddress[] To,
        string Subject,
        string? HtmlContent,
        string? TextContent,
        BrevoAddress? ReplyTo,
        BrevoAddress[]? Cc,
        BrevoAddress[]? Bcc,
        [property: JsonPropertyName("attachment")] BrevoAttachment[]? Attachment);

    private sealed record BrevoAttachment(string Content, string Name);

    private sealed record BrevoSent(string? MessageId, string[]? MessageIds);

    private sealed record BrevoError(string? Code, string? Message);
}
