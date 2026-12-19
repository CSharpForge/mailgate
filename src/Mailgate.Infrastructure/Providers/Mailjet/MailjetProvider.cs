using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers.Mailjet;

public sealed class MailjetOptions
{
    public string ApiKey { get; init; } = string.Empty;

    public string SecretKey { get; init; } = string.Empty;

}

/// <summary>Sends through Mailjet's Send API v3.1 and maps its answers to dispatcher outcomes. See docs/specs/mailjet.md.</summary>
public sealed class MailjetProvider : IEmailProvider
{
    public const string ProviderName = "mailjet";

    private const string Label = "Mailjet";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly HashSet<string> KeyAccountOrSenderCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "mj-0001", "mj-0015", "send-0006", "send-0007", "send-0008",
    };

    private readonly HttpClient _http;
    private readonly MailjetOptions _options;

    public MailjetProvider(HttpClient http, MailjetOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Mailjet API key is missing.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.SecretKey))
        {
            throw new ArgumentException("The Mailjet secret key is missing.", nameof(options));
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

        var message = new MailjetMessage(
            new MailjetAddress(email.FromAddress!, email.FromName),
            Addresses(email, RecipientKind.To)!,
            email.Subject,
            string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
            string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
            email.ReplyTo is null ? null : new MailjetAddress(email.ReplyTo, null),
            Addresses(email, RecipientKind.Cc),
            Addresses(email, RecipientKind.Bcc),
            email.Files.Count == 0 ? null : email.Files.Select(f => new MailjetAttachment(f.ContentType, f.FileName, Convert.ToBase64String(f.Content))).ToArray());

        using var request = new HttpRequestMessage(HttpMethod.Post, "send")
        {
            Content = JsonContent.Create(new MailjetRequest([message]), options: Json),
        };
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:{_options.SecretKey}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var httpStatus = (int)response.StatusCode;
        var body = await ProviderSupport.TryReadJsonAsync<MailjetResponse>(response, Json, ct);
        var first = body?.Messages?.FirstOrDefault();
        var messageFailed = string.Equals(first?.Status, "error", StringComparison.OrdinalIgnoreCase);

        if (httpStatus is >= 200 and < 300 && !messageFailed)
        {
            // MLJ-015: Mailjet gives each recipient its own message id; reports carry that id.
            var ids = new[] { first?.To, first?.Cc, first?.Bcc }
                .Where(list => list is not null)
                .SelectMany(list => list!)
                .Where(r => r.Email is not null && r.MessageId is not null)
                .GroupBy(r => r.Email!.Trim().ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.First().MessageId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return SendResult.Sent(first?.To?.FirstOrDefault()?.MessageId?.ToString()) with { RecipientIds = ids.Count > 0 ? ids : null };
        }

        // Mailjet reports the real reason on the message (or at the top level for whole-request errors).
        var error = first?.Errors?.FirstOrDefault() ?? (body is { ErrorCode: not null } ? new MailjetError(body.ErrorCode, body.StatusCode, body.ErrorMessage) : null);
        var code = error?.ErrorCode;
        var status = error?.StatusCode is > 0 ? error.StatusCode.Value : httpStatus;

        if (status == 429)
        {
            return SendResult.QuotaExceeded("Mailjet reports a sending or rate limit was reached.");
        }

        if (status is 401 or 403 || (code is not null && KeyAccountOrSenderCodes.Contains(code)))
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
                Label,
                code ?? "HTTP " + status,
                ProviderSupport.Sanitise(error?.ErrorMessage, email, _options.ApiKey, _options.SecretKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Mailjet (HTTP {httpStatus}).");
    }

    private sealed record MailjetAddress(string Email, string? Name);

    private static MailjetAddress[]? Addresses(OutgoingEmail email, RecipientKind kind) =>
        email.AddressesOf(kind) is { Count: > 0 } list ? list.Select(a => new MailjetAddress(a, null)).ToArray() : null;

    // Mailjet spells the field HTMLPart.
    private sealed record MailjetMessage(
        MailjetAddress From,
        MailjetAddress[] To,
        string Subject,
        string? TextPart,
        [property: JsonPropertyName("HTMLPart")] string? HtmlPart,
        MailjetAddress? ReplyTo,
        MailjetAddress[]? Cc,
        MailjetAddress[]? Bcc,
        MailjetAttachment[]? Attachments);

    private sealed record MailjetAttachment(string ContentType, string Filename, string Base64Content);

    private sealed record MailjetRequest(MailjetMessage[] Messages);

    private sealed record MailjetError(string? ErrorCode, int? StatusCode, string? ErrorMessage);

    private sealed record MailjetRecipientResult(string? Email, long? MessageId);

    private sealed record MailjetResultMessage(string? Status, MailjetError[]? Errors, MailjetRecipientResult[]? To, MailjetRecipientResult[]? Cc, MailjetRecipientResult[]? Bcc);

    private sealed record MailjetResponse(MailjetResultMessage[]? Messages, string? ErrorCode, int? StatusCode, string? ErrorMessage);
}
