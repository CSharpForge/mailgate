using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.Resend;

public sealed class ResendOptions
{
    public string ApiKey { get; init; } = string.Empty;

}

/// <summary>Sends through Resend's email API and maps its answers to dispatcher outcomes. See docs/specs/resend.md.</summary>
public sealed class ResendProvider : IEmailProvider
{
    public const string ProviderName = "resend";

    private const string Label = "Resend";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly HashSet<string> UsedUpQuota = new(StringComparer.OrdinalIgnoreCase)
    {
        "daily_quota_exceeded", "monthly_quota_exceeded",
    };

    private readonly HttpClient _http;
    private readonly ResendOptions _options;

    public ResendProvider(HttpClient http, ResendOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Resend API key is missing.", nameof(options));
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
                new ResendRequest(
                    From(email),
                    [.. email.AddressesOf(RecipientKind.To)],
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo,
                    email.AddressesOf(RecipientKind.Cc) is { Count: > 0 } cc ? [.. cc] : null,
                    email.AddressesOf(RecipientKind.Bcc) is { Count: > 0 } bcc ? [.. bcc] : null,
                    email.Files.Count == 0 ? null : email.Files.Select(f => new ResendAttachment(Convert.ToBase64String(f.Content), f.FileName, f.ContentType)).ToArray()),
                options: Json),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.ApiKey);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    /// <summary>"Name &lt;address&gt;" with the name reduced to safe characters, so it cannot add recipients or break the header.</summary>
    private string From(OutgoingEmail email)
    {
        // PRV-018: the site's own From address when the message has one, else the shared one.
        var address = email.FromAddress!;
        var safe = new StringBuilder();
        foreach (var c in email.FromName)
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '\'' or '&')
            {
                safe.Append(c);
            }
        }

        var name = safe.ToString().Trim();
        return name.Length == 0 ? address : $"{name} <{address}>";
    }

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
        {
            var sent = await ProviderSupport.TryReadJsonAsync<ResendSent>(response, Json, ct);
            return SendResult.Sent(sent?.Id);
        }

        var error = await ProviderSupport.TryReadJsonAsync<ResendError>(response, Json, ct);
        var name = error?.Name;

        if (status == 429)
        {
            return name is not null && UsedUpQuota.Contains(name)
                ? SendResult.QuotaExceeded("Resend reports the daily or monthly sending quota is used up.")
                : SendResult.TransientFailure($"Resend asked us to slow down ({name ?? "HTTP 429"}); retrying later.");
        }

        if (status is 401 or 403)
        {
            return ProviderSupport.KeyOrAccountProblem(Label, name ?? "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status) || status == 409)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(
                Label, name ?? "HTTP " + status, ProviderSupport.Sanitise(error?.Message, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Resend (HTTP {status}).");
    }

    private sealed record ResendRequest(
        string From,
        string[] To,
        string Subject,
        string? Html,
        string? Text,
        [property: JsonPropertyName("reply_to")] string? ReplyTo,
        string[]? Cc,
        string[]? Bcc,
        ResendAttachment[]? Attachments);

    private sealed record ResendAttachment(
        string Content,
        string Filename,
        [property: JsonPropertyName("content_type")] string ContentType);

    private sealed record ResendSent(string? Id);

    private sealed record ResendError(string? Name, string? Message);
}
