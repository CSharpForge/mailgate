using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Mailgate.Client;

/// <summary>Talks to a mailgate server. See docs/specs/client.md in the mailgate repository.</summary>
public sealed class MailgateClient : IMailgateClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly MailgateClientOptions _options;
    private readonly ILogger? _logger;
    private readonly Uri _root;

    public MailgateClient(HttpClient http, MailgateClientOptions options, ILogger? logger = null)
    {
        var problems = new MailgateClientOptionsValidator().Validate(null, options);
        if (problems.Failed)
        {
            throw new ArgumentException(problems.FailureMessage, nameof(options));
        }

        _http = http;
        _options = options;
        _logger = logger;

        // A trailing slash keeps a path in the address ("https://host/mail" + "v1/emails" = "https://host/mail/v1/emails").
        var address = options.BaseAddress!.ToString();
        _root = new Uri(address.EndsWith('/') ? address : address + "/");
    }

    public async Task<MailgateSendResult> SendAsync(MailgateMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        // One key per call, reused by every retry: if mailgate got the message but the answer was lost, the retry returns the original.
        var key = message.IdempotencyKey ?? Guid.NewGuid().ToString("N");
        // One To address goes as a string, as before; several as an array (send-api.md API-017).
        object to = message.MoreTo is { Count: > 0 } more ? new[] { message.To }.Concat(more).ToArray() : message.To;
        var body = (message.Template is null
            ? new SendBody(to, message.Subject, message.HtmlBody, message.TextBody, message.ReplyTo)
            : new SendBody(to, null, null, null, message.ReplyTo, message.Template, message.Values)) with
        {
            Cc = message.Cc is { Count: > 0 } ? message.Cc : null,
            Bcc = message.Bcc is { Count: > 0 } ? message.Bcc : null,
            Attachments = message.Attachments is { Count: > 0 } files
                ? files.Select(f => new AttachmentBody(f.FileName, f.ContentType, Convert.ToBase64String(f.Content))).ToList()
                : null,
        };

        using var response = await ExecuteAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_root, "v1/emails")) { Content = JsonContent.Create(body, options: Json) };
                request.Headers.Add("Idempotency-Key", key);
                return request;
            },
            ct);

        switch ((int)response.StatusCode)
        {
            case 202:
                var accepted = await TryReadAsync<AcceptedBody>(response, ct);
                return accepted?.Id is { } id && id != Guid.Empty
                    ? new MailgateSendResult.Accepted(id, response.Headers.TryGetValues("Idempotent-Replayed", out var replayed) && replayed.Contains("true"))
                    : throw new MailgateException(MailgateErrorKind.Unexpected, 202, "mailgate accepted the message but its answer could not be read.");

            case 400:
                return new MailgateSendResult.Invalid(await ReadErrorsAsync(response, ct));

            case 422:
                return new MailgateSendResult.Suppressed((await TryReadAsync<SuppressedBody>(response, ct))?.Reason ?? "Unknown");

            default:
                throw Unexpected(response);
        }
    }

    public async Task<MailgateMessageStatus?> GetStatusAsync(Guid id, CancellationToken ct = default)
    {
        using var response = await ExecuteAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_root, $"v1/emails/{id}")), ct);

        return (int)response.StatusCode switch
        {
            200 => await TryReadAsync<MailgateMessageStatus>(response, ct)
                ?? throw new MailgateException(MailgateErrorKind.Unexpected, 200, "mailgate's answer could not be read."),
            404 => null,
            _ => throw Unexpected(response),
        };
    }

    /// <summary>
    /// Sends with retries. Returns the response for every status the callers understand; throws for a rejected key, and for
    /// temporary failures once the attempts run out.
    /// </summary>
    private async Task<HttpResponseMessage> ExecuteAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var attempts = _options.MaxRetries + 1;
        var delay = _options.RetryDelay;
        MailgateException? last = null;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (attempt > 1)
            {
                _logger?.LogWarning("mailgate: attempt {Attempt} of {Attempts} after a temporary failure", attempt, attempts);
                await Task.Delay(delay, ct);
                delay += delay;
            }

            HttpResponseMessage response;
            try
            {
                using var request = build();
                request.Headers.Add("X-Api-Key", _options.ApiKey);
                response = await _http.SendAsync(request, ct);
            }
            catch (HttpRequestException)
            {
                last = new MailgateException(MailgateErrorKind.Unavailable, null, $"mailgate could not be reached after {attempt} attempt(s) (network error).");
                continue;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new MailgateException(MailgateErrorKind.Unavailable, null, $"mailgate did not answer in time after {attempt} attempt(s).");
                continue;
            }

            var status = (int)response.StatusCode;
            if (status is 401 or 403)
            {
                response.Dispose();
                throw new MailgateException(
                    MailgateErrorKind.Unauthorized,
                    status,
                    $"mailgate rejected the API key (HTTP {status}). Check Mailgate:ApiKey and Mailgate:BaseAddress.");
            }

            if (status is 429 or 500 or 502 or 503 or 504)
            {
                response.Dispose();
                last = new MailgateException(
                    status == 429 ? MailgateErrorKind.RateLimited : MailgateErrorKind.Unavailable,
                    status,
                    status == 429
                        ? $"mailgate says this site sent too many requests (HTTP 429) after {attempt} attempt(s)."
                        : $"mailgate was unavailable (HTTP {status}) after {attempt} attempt(s).");
                continue;
            }

            return response;
        }

        throw last!;
    }

    private static MailgateException Unexpected(HttpResponseMessage response) =>
        new(MailgateErrorKind.Unexpected, (int)response.StatusCode, $"mailgate gave an unexpected answer (HTTP {(int)response.StatusCode}).");

    private static async Task<T?> TryReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyDictionary<string, string[]>> ReadErrorsAsync(HttpResponseMessage response, CancellationToken ct) =>
        (await TryReadAsync<ProblemBody>(response, ct))?.Errors ?? new Dictionary<string, string[]>();

    private sealed record SendBody(
        object To,
        string? Subject,
        string? HtmlBody,
        string? TextBody,
        string? ReplyTo,
        string? Template = null,
        IReadOnlyDictionary<string, object?>? Values = null)
    {
        public IReadOnlyList<string>? Cc { get; init; }

        public IReadOnlyList<string>? Bcc { get; init; }

        public IReadOnlyList<AttachmentBody>? Attachments { get; init; }
    }

    private sealed record AttachmentBody(string Filename, string? ContentType, string Content);

    private sealed record AcceptedBody(Guid? Id);

    private sealed record SuppressedBody(string? Reason);

    private sealed record ProblemBody(Dictionary<string, string[]>? Errors);
}
