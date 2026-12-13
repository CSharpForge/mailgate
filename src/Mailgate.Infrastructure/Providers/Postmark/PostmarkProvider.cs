using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.Postmark;

public sealed class PostmarkOptions
{
    public string ServerToken { get; init; } = string.Empty;

    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through Postmark's email API and maps its answers to dispatcher outcomes. See docs/specs/postmark.md.</summary>
public sealed class PostmarkProvider : IEmailProvider
{
    public const string ProviderName = "postmark";

    private const string Label = "Postmark";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Token, sender signature, account approval, message stream and IP allow-list problems: the owner fixes these (PMK-006).</summary>
    private static readonly HashSet<int> AccountCodes = [10, 400, 401, 412, 413, 1235, 1236, 1454, 1480];

    private readonly HttpClient _http;
    private readonly PostmarkOptions _options;

    public PostmarkProvider(HttpClient http, PostmarkOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ServerToken))
        {
            throw new ArgumentException("The Postmark server token is missing.", nameof(options));
        }

        if (!EmailAddressRules.IsPlainAddress(options.SenderAddress))
        {
            throw new ArgumentException("The From address is missing or invalid.", nameof(options));
        }

        _http = http;
        _options = options;
    }

    public string Name => ProviderName;

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        // PRV-018: the site's own From address when the message has one, else the shared one.
        var address = email.FromAddress ?? _options.SenderAddress;
        var name = ProviderText.SafeName(email.FromName);

        using var request = new HttpRequestMessage(HttpMethod.Post, "email")
        {
            Content = JsonContent.Create(
                new PostmarkRequest(
                    name is null ? address : $"{name} <{address}>",
                    email.To,
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo,
                    "outbound",
                    TrackOpens: false,
                    TrackLinks: "None"),
                options: Json),
        };
        request.Headers.Add("X-Postmark-Server-Token", _options.ServerToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var answer = await ProviderSupport.TryReadJsonAsync<PostmarkAnswer>(response, Json, ct);
        var code = answer?.ErrorCode ?? 0;

        if (status is >= 200 and < 300 && code == 0)
        {
            return SendResult.Sent(WebhookSupport.Id(answer?.MessageID));
        }

        if (status == 402 || code == 405 || ProviderText.SpeaksOfQuota(answer?.Message))
        {
            return SendResult.QuotaExceeded("Postmark reports the account cannot send more this month.");
        }

        if (status == 401 || AccountCodes.Contains(code))
        {
            return ProviderSupport.KeyOrAccountProblem(Label, code == 0 ? "HTTP " + status : "ErrorCode " + code);
        }

        if (status == 429 || ProviderSupport.IsServerSide(status))
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500 || code != 0)
        {
            return ProviderSupport.MessageRejected(Label, "ErrorCode " + code, ProviderSupport.Sanitise(answer?.Message, email, _options.ServerToken));
        }

        return SendResult.TransientFailure($"Unexpected answer from Postmark (HTTP {status}).");
    }

    private sealed record PostmarkRequest(
        string From,
        string To,
        string Subject,
        string? HtmlBody,
        string? TextBody,
        string? ReplyTo,
        string MessageStream,
        bool TrackOpens,
        string TrackLinks);

    private sealed record PostmarkAnswer(int ErrorCode, string? Message, string? MessageID);
}
