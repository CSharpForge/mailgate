using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Core.Submission;

namespace Mailgate.Infrastructure.Providers.Mailgun;

public sealed class MailgunOptions
{
    private static readonly Uri Us = new("https://api.mailgun.net/");
    private static readonly Uri Eu = new("https://api.eu.mailgun.net/");

    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The sending domain as added in Mailgun, for example mail.example.com.</summary>
    public string Domain { get; init; } = string.Empty;

    /// <summary>The From address on that domain.</summary>
    public string SenderAddress { get; init; } = string.Empty;

    /// <summary>The API base address for a region: US (the default when empty) or EU. Anything else is refused.</summary>
    public static Uri BaseAddressFor(string? region)
    {
        if (string.IsNullOrWhiteSpace(region) || string.Equals(region.Trim(), "US", StringComparison.OrdinalIgnoreCase))
        {
            return Us;
        }

        if (string.Equals(region.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            return Eu;
        }

        throw new ArgumentException("The Mailgun region must be US or EU.", nameof(region));
    }
}

/// <summary>Sends through Mailgun's messages API and maps its answers to dispatcher outcomes. See docs/specs/mailgun.md.</summary>
public sealed class MailgunProvider : IEmailProvider
{
    public const string ProviderName = "mailgun";

    private const string Label = "Mailgun";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly MailgunOptions _options;
    private readonly AuthenticationHeaderValue _authorization;

    public MailgunProvider(HttpClient http, MailgunOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Mailgun API key is missing.", nameof(options));
        }

        if (!IsPlainHostName(options.Domain))
        {
            throw new ArgumentException(
                "The Mailgun sending domain is missing or not a plain host name.", nameof(options));
        }

        if (!EmailAddressRules.IsPlainAddress(options.SenderAddress))
        {
            throw new ArgumentException("The From address is missing or invalid.", nameof(options));
        }

        _http = http;
        _options = options;
        _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("api:" + options.ApiKey)));
    }

    public string Name => ProviderName;

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(From(email)), "from" },
            { new StringContent(email.To), "to" },
            { new StringContent(email.Subject), "subject" },
        };
        if (!string.IsNullOrEmpty(email.HtmlBody))
        {
            form.Add(new StringContent(email.HtmlBody), "html");
        }

        if (!string.IsNullOrEmpty(email.TextBody))
        {
            form.Add(new StringContent(email.TextBody), "text");
        }

        if (email.ReplyTo is not null)
        {
            form.Add(new StringContent(email.ReplyTo), "h:Reply-To");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"v3/{_options.Domain}/messages") { Content = form };
        request.Headers.Authorization = _authorization;

        return await ProviderSupport.GuardAsync(Label, ct, async () =>
        {
            using var response = await _http.SendAsync(request, ct);
            return await ClassifyAsync(response, email, ct);
        });
    }

    /// <summary>Letters, digits and hyphens in dot-separated labels: nothing that could change the request path.</summary>
    private static bool IsPlainHostName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253)
        {
            return false;
        }

        return domain.Split('.').All(label =>
            label.Length is > 0 and <= 63
            && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            && label[0] != '-' && label[^1] != '-');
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
        var answer = await ProviderSupport.TryReadJsonAsync<MailgunAnswer>(response, Json, ct);

        if (status is >= 200 and < 300)
        {
            return SendResult.Sent(ProviderMessageIds.Normalize(answer?.Id));
        }

        if (status is 429 or 420)
        {
            return SendResult.TransientFailure($"Mailgun asked us to slow down (HTTP {status}); retrying later.");
        }

        if (status is 401 or 403)
        {
            return ProviderSupport.KeyOrAccountProblem(Label, "HTTP " + status);
        }

        if (ProviderSupport.IsServerSide(status) || status == 409)
        {
            return ProviderSupport.ServerProblem(Label, status);
        }

        if (status is >= 400 and < 500)
        {
            return ProviderSupport.MessageRejected(
                Label, "HTTP " + status, ProviderSupport.Sanitise(answer?.Message, email, _options.ApiKey));
        }

        return SendResult.TransientFailure($"Unexpected answer from Mailgun (HTTP {status}).");
    }

    private sealed record MailgunAnswer(string? Id, string? Message);
}
