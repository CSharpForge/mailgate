using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.ElasticEmail;

public sealed class ElasticEmailOptions
{
    /// <summary>An API key with the SendHttp access level.</summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The From address on a domain verified in Elastic Email.</summary>
    public string SenderAddress { get; init; } = string.Empty;
}

/// <summary>Sends through Elastic Email's v4 transactional API and maps its answers to dispatcher outcomes. See docs/specs/elasticemail.md.</summary>
public sealed class ElasticEmailProvider : IEmailProvider
{
    public const string ProviderName = "elasticemail";

    private const string Label = "Elastic Email";

    /// <summary>Elastic Email's field names are PascalCase, as the records below declare them.</summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Elastic Email answers 400 (it has no 401 or 403) for a missing, wrong or deleted key and for a key or account without access.</summary>
    private static readonly string[] KeyProblems = ["APIKey", "Access Denied"];

    private readonly HttpClient _http;
    private readonly ElasticEmailOptions _options;

    public ElasticEmailProvider(HttpClient http, ElasticEmailOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Elastic Email API key is missing.", nameof(options));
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
        var parts = new List<BodyPart>();
        if (!string.IsNullOrEmpty(email.HtmlBody))
        {
            parts.Add(new BodyPart("HTML", email.HtmlBody, "utf-8"));
        }

        if (!string.IsNullOrEmpty(email.TextBody))
        {
            parts.Add(new BodyPart("PlainText", email.TextBody, "utf-8"));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "emails/transactional")
        {
            Content = JsonContent.Create(
                new TransactionalMessage(new Recipients([email.To]), new Content(From(email), email.ReplyTo, email.Subject, parts)),
                options: Json),
        };
        request.Headers.Add("X-ElasticEmail-ApiKey", _options.ApiKey);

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
        if (status is >= 200 and < 300)
        {
            var sent = await ProviderSupport.TryReadJsonAsync<Sent>(response, Json, ct);
            return SendResult.Sent(sent?.MessageID);
        }

        var error = (await ProviderSupport.TryReadJsonAsync<Failure>(response, Json, ct))?.Error;

        if (status == 412)
        {
            return SendResult.QuotaExceeded("Elastic Email reports an account or plan limit (HTTP 412).");
        }

        if (status == 429)
        {
            return SendResult.TransientFailure("Elastic Email asked us to slow down (HTTP 429); retrying later.");
        }

        if (status is 401 or 403 || (status == 400 && error is not null && KeyProblems.Any(p => error.TrimStart().StartsWith(p, StringComparison.OrdinalIgnoreCase))))
        {
            return ProviderSupport.KeyOrAccountProblem(Label, "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status) || status == 409)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(Label, "HTTP " + status, ProviderSupport.Sanitise(error, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Elastic Email (HTTP {status}).");
    }

    private sealed record TransactionalMessage(Recipients Recipients, Content Content);

    private sealed record Recipients(string[] To);

    private sealed record Content(string From, string? ReplyTo, string Subject, List<BodyPart> Body);

    private sealed record BodyPart(string ContentType, string Content, string Charset);

    private sealed record Sent(string? TransactionID, string? MessageID);

    private sealed record Failure(string? Error);
}
