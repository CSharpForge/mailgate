using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.Mailtrap;

public sealed class MailtrapOptions
{
    public string ApiToken { get; init; } = string.Empty;

    /// <summary>The From address on a domain verified in Mailtrap.</summary>
    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through Mailtrap's Email Sending API and maps its answers to dispatcher outcomes. See docs/specs/mailtrap.md.</summary>
public sealed partial class MailtrapProvider : IEmailProvider
{
    public const string ProviderName = "mailtrap";

    private const string Label = "Mailtrap";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly MailtrapOptions _options;

    public MailtrapProvider(HttpClient http, MailtrapOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiToken))
        {
            throw new ArgumentException("The Mailtrap API token is missing. Set Mailgate:Mailtrap:ApiToken.", nameof(options));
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
        var payload = new MailtrapRequest(
            new MailtrapAddress(_options.SenderAddress, email.FromName),
            [new MailtrapAddress(email.To, null)],
            email.Subject,
            string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
            string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
            email.ReplyTo is null ? null : new MailtrapAddress(email.ReplyTo, null));

        using var request = new HttpRequestMessage(HttpMethod.Post, "send") { Content = JsonContent.Create(payload, options: Json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiToken);
        // Mailtrap asks for a normal User-Agent; bare requests may be blocked at its edge.
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("mailgate", "1.0"));

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
        {
            var sent = await ProviderSupport.TryReadJsonAsync<MailtrapSent>(response, Json, ct);
            return SendResult.Sent(sent?.MessageIds?.FirstOrDefault());
        }

        var error = await ProviderSupport.TryReadJsonAsync<MailtrapError>(response, Json, ct);
        var text = string.Join("; ", error?.Errors ?? []);

        // Mailtrap does not document its used-up-limit answer for the API; this follows the wording of its SMTP message.
        if (status == 429 || (status is >= 400 and < 500 && LimitReached().IsMatch(text)))
        {
            return SendResult.QuotaExceeded("Mailtrap reports the sending limit is reached.");
        }

        if (status is 401 or 403)
        {
            return ProviderSupport.KeyOrAccountProblem(Label, "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status))
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(
                Label, "HTTP " + status, ProviderSupport.Sanitise(text, email, _options.ApiToken));
        }

        return SendResult.TransientFailure($"Unexpected answer from Mailtrap (HTTP {status}).");
    }

    [GeneratedRegex(@"(daily|monthly|messages?)\W+(\w+\W+){0,3}limit|limit\W+(\w+\W+){0,3}reached", RegexOptions.IgnoreCase)]
    private static partial Regex LimitReached();

    private sealed record MailtrapAddress(string Email, string? Name);

    private sealed record MailtrapRequest(
        MailtrapAddress From,
        MailtrapAddress[] To,
        string Subject,
        string? Text,
        string? Html,
        [property: JsonPropertyName("reply_to")] MailtrapAddress? ReplyTo);

    private sealed record MailtrapSent([property: JsonPropertyName("message_ids")] string[]? MessageIds);

    private sealed record MailtrapError(string[]? Errors);
}
