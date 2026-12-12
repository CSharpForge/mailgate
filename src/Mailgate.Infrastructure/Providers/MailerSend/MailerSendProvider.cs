using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.MailerSend;

public sealed class MailerSendOptions
{
    public string ApiToken { get; init; } = string.Empty;

    /// <summary>The From address on a domain verified in MailerSend.</summary>
    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through MailerSend's email API and maps its answers to dispatcher outcomes. See docs/specs/mailersend.md.</summary>
public sealed class MailerSendProvider : IEmailProvider
{
    public const string ProviderName = "mailersend";

    private const string Label = "MailerSend";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Daily API quota used up (429).</summary>
    private const string DailyQuota = "#MS42901";

    /// <summary>Monthly overage limit, email usage limit and trial domain quota (422).</summary>
    private static readonly string[] UsedUpAllowance = ["#MS42242", "#MS42204", "#MS42222"];

    /// <summary>The From domain is not verified (422): the owner's to fix.</summary>
    private const string UnverifiedDomain = "#MS42207";

    private readonly HttpClient _http;
    private readonly MailerSendOptions _options;

    public MailerSendProvider(HttpClient http, MailerSendOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiToken))
        {
            throw new ArgumentException("The MailerSend API token is missing. Set Mailgate:MailerSend:ApiToken.", nameof(options));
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
        using var request = new HttpRequestMessage(HttpMethod.Post, "email")
        {
            Content = JsonContent.Create(
                new MailerSendRequest(
                    new Address(_options.SenderAddress, SafeName(email.FromName)),
                    [new Address(email.To, null)],
                    email.Subject,
                    string.IsNullOrEmpty(email.HtmlBody) ? null : email.HtmlBody,
                    string.IsNullOrEmpty(email.TextBody) ? null : email.TextBody,
                    email.ReplyTo is null ? null : new Address(email.ReplyTo, null)),
                options: Json),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.ApiToken);

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    /// <summary>The display name reduced to safe characters (MailerSend refuses &lt; and &gt;), or null when nothing is left.</summary>
    private static string? SafeName(string displayName)
    {
        var safe = new StringBuilder();
        foreach (var c in displayName)
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '\'' or '&')
            {
                safe.Append(c);
            }
        }

        var name = safe.ToString().Trim();
        return name.Length == 0 ? null : name;
    }

    private async Task<SendResult> ClassifyAsync(HttpResponseMessage response, OutgoingEmail email, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var answer = await ProviderSupport.TryReadJsonAsync<MailerSendAnswer>(response, Json, ct);

        if (status is >= 200 and < 300)
        {
            var messageId = response.Headers.TryGetValues("x-message-id", out var ids) ? ids.FirstOrDefault() : null;
            if (string.IsNullOrWhiteSpace(messageId) && Warned(answer, "ALL_SUPPRESSED"))
            {
                return SendResult.PermanentFailure("MailerSend did not send the message: the recipient is on its suppression list (ALL_SUPPRESSED).");
            }

            return SendResult.Sent(string.IsNullOrWhiteSpace(messageId) ? null : messageId.Trim());
        }

        var reasons = Reasons(answer);

        if (status == 429)
        {
            var noQuotaLeft = response.Headers.TryGetValues("x-apiquota-remaining", out var remaining) && remaining.FirstOrDefault()?.Trim() == "0";
            return noQuotaLeft || reasons.Any(r => r.Contains(DailyQuota, StringComparison.Ordinal))
                ? SendResult.QuotaExceeded("MailerSend reports the daily API quota is used up.")
                : SendResult.TransientFailure("MailerSend asked us to slow down (HTTP 429); retrying later.");
        }

        if (status == 422 && reasons.Any(r => UsedUpAllowance.Any(code => r.Contains(code, StringComparison.Ordinal))))
        {
            return SendResult.QuotaExceeded("MailerSend reports the email allowance is used up.");
        }

        if (status is 401 or 403 || (status == 422 && reasons.Any(r => r.Contains(UnverifiedDomain, StringComparison.Ordinal))))
        {
            return ProviderSupport.KeyOrAccountProblem(Label, "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status) || status is 409 or 421)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            var reason = string.Join("; ", reasons.Count > 1 ? reasons.Skip(1) : reasons);
            return ProviderSupport.MessageRejected(Label, "HTTP " + status, ProviderSupport.Sanitise(reason, email, _options.ApiToken));
        }

        return SendResult.TransientFailure($"Unexpected answer from MailerSend (HTTP {status}).");
    }

    private static bool Warned(MailerSendAnswer? answer, string type) =>
        answer?.Warnings is { ValueKind: JsonValueKind.Array } warnings
        && warnings.EnumerateArray().Any(w => w.ValueKind == JsonValueKind.Object
            && w.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == type);

    /// <summary>The top-level message first, then every text in "errors" (a map of field names to lists of texts).</summary>
    private static List<string> Reasons(MailerSendAnswer? answer)
    {
        var reasons = new List<string>();
        if (!string.IsNullOrWhiteSpace(answer?.Message))
        {
            reasons.Add(answer.Message);
        }

        if (answer?.Errors is { ValueKind: JsonValueKind.Object } errors)
        {
            foreach (var field in errors.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Array)
                {
                    reasons.AddRange(field.Value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                }
                else if (field.Value.ValueKind == JsonValueKind.String)
                {
                    reasons.Add(field.Value.GetString()!);
                }
            }
        }

        return reasons;
    }

    private sealed record MailerSendRequest(
        Address From,
        Address[] To,
        string Subject,
        string? Html,
        string? Text,
        [property: JsonPropertyName("reply_to")] Address? ReplyTo);

    private sealed record Address(string Email, string? Name);

    private sealed record MailerSendAnswer(string? Message, JsonElement? Errors, JsonElement? Warnings);
}
