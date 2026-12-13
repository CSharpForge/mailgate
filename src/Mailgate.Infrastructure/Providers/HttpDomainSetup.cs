using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Providers;

/// <summary>One answer of a provider's API: the HTTP status, the body as JSON (when it is JSON) and as text.</summary>
internal sealed record ApiAnswer(int Status, JsonElement? Json)
{
    public bool Ok => Status is >= 200 and < 300;

    /// <summary>The JSON body, or an empty object when the body was not JSON.</summary>
    public JsonElement Body => Json ?? EmptyObject;

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();
}

/// <summary>A provider answer that ends the call: its message (for the owner, with no credential) becomes the Failed state's detail.</summary>
internal sealed class DomainSetupFailure(string message) : Exception(message);

/// <summary>
/// What every provider's domain setup shares (domains.md DOM-015): sending JSON requests with the provider's credential, turning network
/// errors, timeouts, refusals and unreadable answers into a Failed state whose detail never contains a credential, and reading records.
/// </summary>
internal abstract class HttpDomainSetup(HttpClient http, string label, params string?[] secrets) : IDomainSetup
{
    private const int MaxDetailLength = 200;

    protected string Label { get; } = label;

    public abstract Task<DomainStatus> GetAsync(string domain, CancellationToken ct = default);

    public abstract Task<DomainStatus> AddAsync(string domain, CancellationToken ct = default);

    public abstract Task<DomainStatus> VerifyAsync(string domain, CancellationToken ct = default);

    /// <summary>Adds the provider's credential (and Accept) to a request.</summary>
    protected abstract void Authorise(HttpRequestMessage request);

    /// <summary>The provider's own error text in an answer, if any.</summary>
    protected abstract string? ErrorText(ApiAnswer answer);

    /// <summary>Runs one setup step; any failure becomes a Failed state. A cancellation the caller asked for propagates.</summary>
    protected async Task<DomainStatus> Run(CancellationToken ct, Func<Task<DomainStatus>> step)
    {
        try
        {
            return await step();
        }
        catch (DomainSetupFailure failure)
        {
            return DomainStatus.Failed(failure.Message);
        }
        catch (HttpRequestException)
        {
            return DomainStatus.Failed($"Could not reach {Label} (network error).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return DomainStatus.Failed($"{Label} did not answer in time.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return DomainStatus.Failed($"{Label} gave an answer mailgate could not read.");
        }
    }

    protected async Task<ApiAnswer> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        Authorise(request);
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonElement? json = null;
        try
        {
            if (text.Length > 0)
            {
                using var doc = JsonDocument.Parse(text);
                json = doc.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
            json = null;
        }

        return new ApiAnswer((int)response.StatusCode, json);
    }

    /// <summary>The failure for an answer that is not a success: a refused key, or the provider's reason.</summary>
    protected DomainSetupFailure Refused(ApiAnswer answer)
    {
        if (answer.Status is 401 or 403)
        {
            return new DomainSetupFailure($"{Label} refused the key, or the key may not manage domains (HTTP {answer.Status}).");
        }

        var reason = Clean(ErrorText(answer));
        return new DomainSetupFailure($"{Label} answered HTTP {answer.Status}" + (reason.Length > 0 ? ": " + reason : "."));
    }

    /// <summary>The provider's text without credentials or control characters, shortened.</summary>
    protected string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        foreach (var secret in secrets.Where(s => !string.IsNullOrEmpty(s)).OrderByDescending(s => s!.Length))
        {
            text = text.Replace(secret!, "[removed]", StringComparison.Ordinal);
        }

        text = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return text.Length > MaxDetailLength ? text[..MaxDetailLength] : text;
    }

    protected static bool Mentions(string? text, params string[] words) =>
        text is not null && words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    protected static RequiredRecord Record(string type, string name, string value, string purpose, int? priority = null) =>
        new(new DnsRecord(type, name, value, priority), purpose);

    protected static string Path(string segment) => Uri.EscapeDataString(segment);
}

/// <summary>Reading JSON answers without exceptions for missing or mistyped properties.</summary>
internal static class JsonRead
{
    public static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    public static string? Text(JsonElement element, string name) =>
        Get(element, name) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    public static bool Flag(JsonElement element, string name) => Get(element, name) is { ValueKind: JsonValueKind.True };

    public static int? Number(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    public static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    /// <summary>The first object in a path of properties, such as data → domains.</summary>
    public static JsonElement? Path(JsonElement element, params string[] names)
    {
        JsonElement? current = element;
        foreach (var name in names)
        {
            current = current is { } c ? Get(c, name) : null;
        }

        return current;
    }
}
