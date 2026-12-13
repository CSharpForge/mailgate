using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.Smtp2go;

public sealed class Smtp2goOptions
{
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The From address on a sender domain verified in SMTP2GO.</summary>
    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through SMTP2GO's email API and maps its answers to dispatcher outcomes. See docs/specs/smtp2go.md.</summary>
public sealed class Smtp2goProvider : IEmailProvider
{
    public const string ProviderName = "smtp2go";

    private const string Label = "SMTP2GO";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly Smtp2goOptions _options;

    public Smtp2goProvider(HttpClient http, Smtp2goOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The SMTP2GO API key is missing.", nameof(options));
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
        using var request = new HttpRequestMessage(HttpMethod.Post, "email/send")
        {
            Content = JsonContent.Create(
                new Smtp2goRequest(
                    Sender(email),
                    [email.To],
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo is null ? null : [new Smtp2goHeader("Reply-To", email.ReplyTo)]),
                options: Json),
        };
        request.Headers.Add("X-Smtp2go-Api-Key", _options.ApiKey);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    /// <summary>"Name &lt;address&gt;" with the name reduced to safe characters, so it cannot add recipients or break the header.</summary>
    private string Sender(OutgoingEmail email)
    {
        // PRV-018: the site's own From address when the message has one, else the shared one.
        var address = email.FromAddress ?? _options.SenderAddress;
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
        var answer = await ProviderSupport.TryReadJsonAsync<Smtp2goAnswer>(response, Json, ct);

        if (status is >= 200 and < 300)
        {
            // SMTP2GO answers 200 even when the send failed; the counts say what happened.
            var data = answer?.Data;
            var failures = data?.Failures is { ValueKind: JsonValueKind.Array } list ? list.GetArrayLength() : 0;
            if (data?.Failed > 0 || failures > 0)
            {
                var reason = ProviderSupport.Sanitise(FailureText(data?.Failures), email, _options.ApiKey);
                return SendResult.TransientFailure(
                    "SMTP2GO accepted the request but reported the send as failed" + (reason.Length > 0 ? ": " + reason : "."));
            }

            return SendResult.Sent(data?.EmailId);
        }

        var code = Shorten(answer?.Data?.ErrorCode ?? answer?.ErrorCode);
        var message = answer?.Data?.Error ?? answer?.Error;

        if (status == 402)
        {
            return SendResult.QuotaExceeded($"SMTP2GO refused the send ({code ?? "HTTP 402"}); treating its quota as used up.");
        }

        if (status == 429)
        {
            return SendResult.TransientFailure("SMTP2GO asked us to slow down (HTTP 429); retrying later.");
        }

        if (status is 401 or 403)
        {
            return ProviderSupport.KeyOrAccountProblem(Label, code ?? "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status) || status == 409)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(Label, code ?? "HTTP " + status, ProviderSupport.Sanitise(message, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from SMTP2GO (HTTP {status}).");
    }

    /// <summary>The text of each entry in "failures" (strings as they are, anything else as its string values), joined.</summary>
    private static string? FailureText(JsonElement? failures)
    {
        if (failures is not { ValueKind: JsonValueKind.Array } list)
        {
            return null;
        }

        static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => [element.GetString()!],
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
            _ => [],
        };

        return string.Join("; ", Strings(list));
    }

    /// <summary>"E_ApiResponseCodes.NON_VALIDATING_IN_PAYLOAD" becomes "NON_VALIDATING_IN_PAYLOAD".</summary>
    private static string? Shorten(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var dot = code.LastIndexOf('.');
        var shortCode = dot >= 0 ? code[(dot + 1)..] : code;
        return shortCode.Length > 80 ? shortCode[..80] : shortCode;
    }

    private sealed record Smtp2goRequest(
        string Sender,
        string[] To,
        string Subject,
        [property: JsonPropertyName("html_body")] string? HtmlBody,
        [property: JsonPropertyName("text_body")] string? TextBody,
        [property: JsonPropertyName("custom_headers")] Smtp2goHeader[]? CustomHeaders);

    private sealed record Smtp2goHeader(string Header, string Value);

    private sealed record Smtp2goAnswer(
        Smtp2goData? Data,
        string? Error,
        [property: JsonPropertyName("error_code")] string? ErrorCode);

    private sealed record Smtp2goData(
        int? Succeeded,
        int? Failed,
        JsonElement? Failures,
        [property: JsonPropertyName("email_id")] string? EmailId,
        string? Error,
        [property: JsonPropertyName("error_code")] string? ErrorCode);
}
