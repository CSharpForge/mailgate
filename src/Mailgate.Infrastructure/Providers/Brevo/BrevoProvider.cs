using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.Brevo;

public sealed class BrevoOptions
{
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The From address on the shared sending domain, authenticated in Brevo.</summary>
    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through Brevo's transactional email API and maps its answers to dispatcher outcomes. See docs/specs/brevo.md.</summary>
public sealed class BrevoProvider : IEmailProvider
{
    public const string ProviderName = "brevo";

    private const int MaxNameLength = 70;
    private const int MaxDetailLength = 200;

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
            throw new ArgumentException("The Brevo API key is missing. Set Mailgate:Brevo:ApiKey.", nameof(options));
        }

        if (!EmailAddressRules.IsPlainAddress(options.SenderAddress))
        {
            throw new ArgumentException("The sender address is missing or invalid. Set Mailgate:Sender:Address.", nameof(options));
        }

        _http = http;
        _options = options;
    }

    public string Name => ProviderName;

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "smtp/email")
        {
            Content = JsonContent.Create(ToRequest(email), options: Json),
        };
        request.Headers.Add("api-key", _options.ApiKey);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        }
        catch (HttpRequestException)
        {
            return SendResult.TransientFailure("Could not reach Brevo (network error).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SendResult.TransientFailure("Brevo did not answer in time.");
        }
    }

    private BrevoRequest ToRequest(OutgoingEmail email)
    {
        var name = email.FromName.Length > MaxNameLength ? email.FromName[..MaxNameLength] : email.FromName;

        // Brevo documents htmlContent as required when no template is used, so text-only mail gets an HTML twin.
        var html = email.HtmlBody ?? (email.TextBody is null ? null : TextToHtml(email.TextBody));

        return new BrevoRequest(
            new BrevoAddress(_options.SenderAddress, name),
            [new BrevoAddress(email.To, null)],
            email.Subject,
            html,
            email.TextBody,
            email.ReplyTo is null ? null : new BrevoAddress(email.ReplyTo, null));
    }

    private static string TextToHtml(string text) =>
        "<p>" + WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br>") + "</p>";

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is 201 or 202)
        {
            return SendResult.Sent();
        }

        var (code, message) = await ReadErrorAsync(response, ct);

        if (status == 429 || (code is not null && CreditCodes.Contains(code)))
        {
            return SendResult.QuotaExceeded("Brevo reports the sending limit or credits are used up.");
        }

        if (status is 401 or 403 || (code is not null && KeyOrAccountCodes.Contains(code)))
        {
            return SendResult.TransientFailure(
                $"Brevo rejected the API key or account ({code ?? "HTTP " + status}). Check the key and account in Brevo.");
        }

        if (status == 408 || status >= 500)
        {
            return SendResult.TransientFailure($"Brevo answered HTTP {status}.");
        }

        if (status is >= 400 and < 500)
        {
            var reason = Sanitise(message, email);
            return SendResult.PermanentFailure(
                $"Brevo rejected the message ({code ?? "HTTP " + status})" + (reason.Length > 0 ? ": " + reason : "."));
        }

        return SendResult.TransientFailure($"Unexpected answer from Brevo (HTTP {status}).");
    }

    private static async Task<(string? Code, string? Message)> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var error = await response.Content.ReadFromJsonAsync<BrevoError>(Json, ct);
            return (error?.Code, error?.Message);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    /// <summary>Removes anything that could identify the message, then shortens. Brevo may echo addresses back.</summary>
    private string Sanitise(string? message, OutgoingEmail email)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var text = message;
        var secrets = new[] { email.HtmlBody, email.TextBody, email.Subject, email.To, email.ReplyTo, _options.ApiKey }
            .Where(s => !string.IsNullOrEmpty(s))
            .OrderByDescending(s => s!.Length);
        foreach (var secret in secrets)
        {
            text = text.Replace(secret!, "[removed]", StringComparison.OrdinalIgnoreCase);
        }

        text = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return text.Length > MaxDetailLength ? text[..MaxDetailLength] : text;
    }

    private sealed record BrevoAddress(string Email, string? Name);

    private sealed record BrevoRequest(
        BrevoAddress Sender,
        BrevoAddress[] To,
        string Subject,
        string? HtmlContent,
        string? TextContent,
        BrevoAddress? ReplyTo);

    private sealed record BrevoError(string? Code, string? Message);
}
