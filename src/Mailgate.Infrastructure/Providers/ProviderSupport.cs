using System.Net.Http.Json;
using System.Text.Json;
using Mailgate.Core.Queue;

namespace Mailgate.Infrastructure.Providers;

/// <summary>Behaviour every HTTP provider adapter shares: safe error text, network/timeout handling, JSON reading.</summary>
internal static class ProviderSupport
{
    private const int MaxDetailLength = 200;

    /// <summary>
    /// Runs one send. A network error or a timeout becomes a temporary failure. A cancellation the caller asked for
    /// (shutdown) propagates so the dispatcher can stop.
    /// </summary>
    public static async Task<SendResult> GuardAsync(string provider, CancellationToken ct, Func<Task<SendResult>> send)
    {
        try
        {
            return await send();
        }
        catch (HttpRequestException)
        {
            return SendResult.TransientFailure($"Could not reach {provider} (network error).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SendResult.TransientFailure($"{provider} did not answer in time.");
        }
    }

    /// <summary>A bad key, suspended account or unverified sender is the owner's to fix: keep the message and retry later.</summary>
    public static SendResult KeyOrAccountProblem(string provider, string what) =>
        SendResult.TransientFailure(
            $"{provider} rejected the API key or account ({what}); the sender address or domain may need verifying. Check them in {provider}.") with { NeedsOwner = true };

    public static SendResult ServerProblem(string provider, int status) =>
        SendResult.TransientFailure($"{provider} answered HTTP {status}.");

    public static SendResult MessageRejected(string provider, string what, string reason) =>
        SendResult.PermanentFailure($"{provider} rejected the message ({what})" + (reason.Length > 0 ? ": " + reason : "."));

    public static bool IsServerSide(int status) => status == 408 || status >= 500;

    /// <summary>PRV-018: there is no shared From address, so a message without its site's From address cannot be sent anywhere.</summary>
    public static SendResult NoFromAddress => SendResult.PermanentFailure("The message has no From address: its site needs one (admin Sites page).");

    /// <summary>Removes anything that could identify the message or the account, then shortens. Providers may echo addresses back.</summary>
    public static string Sanitise(string? message, OutgoingEmail email, params string?[] credentials)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var text = message;
        var secrets = new[] { email.HtmlBody, email.TextBody, email.Subject, email.To, email.ReplyTo }
            .Concat(email.AllRecipients.Select(r => r.Address))
            .Concat(email.Files.Select(f => f.FileName))
            .Concat(credentials)
            .Where(s => !string.IsNullOrEmpty(s))
            .OrderByDescending(s => s!.Length);
        foreach (var secret in secrets)
        {
            text = text.Replace(secret!, "[removed]", StringComparison.OrdinalIgnoreCase);
        }

        text = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return text.Length > MaxDetailLength ? text[..MaxDetailLength] : text;
    }

    /// <summary>Reads a JSON body, returning null when it is not the expected shape.</summary>
    public static async Task<T?> TryReadJsonAsync<T>(HttpResponseMessage response, JsonSerializerOptions options, CancellationToken ct)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(options, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }
}
