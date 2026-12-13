using System.Net.Http.Headers;
using System.Text.Json;
using Mailgate.Core.Providers;

namespace Mailgate.Infrastructure.Providers;

/// <summary>
/// The read-only requests that check a provider's keys when it is saved (provider-setup.md PRV-021). A 2xx answer means the key works unless
/// the adapter says otherwise; the adapter decides which answers are a refusal; anything else, a network error or a timeout means the check
/// proves nothing. Messages name the provider and the HTTP status only, never a key or the provider's text.
/// </summary>
internal static class KeyChecks
{
    /// <summary>One check: GET <paramref name="path"/> with <paramref name="authorise"/>, then <paramref name="judge"/> on status and body.</summary>
    public static async Task<KeyCheck> GetAsync(
        HttpClient http,
        string label,
        string path,
        Action<HttpRequestMessage> authorise,
        Func<int, JsonElement, KeyCheck?> judge,
        CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            authorise(request);
            using var response = await http.SendAsync(request, ct);
            var status = (int)response.StatusCode;
            var body = Parse(await response.Content.ReadAsStringAsync(ct));
            return judge(status, body)
                ?? (status is >= 200 and < 300 ? KeyCheck.Works : KeyCheck.Unreachable($"{label} answered HTTP {status}, which does not show whether the key works."));
        }
        catch (HttpRequestException)
        {
            return KeyCheck.Unreachable($"Could not reach {label} (network error).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return KeyCheck.Unreachable($"{label} did not answer in time.");
        }
    }

    public static KeyCheck Refused(string field, string label, int status) =>
        KeyCheck.Refused(field, $"{label} refused this key (HTTP {status}). Check that it was copied whole and has not been deleted.");

    public static KeyCheck NotAllowed(string field, string label, int status, string what) =>
        KeyCheck.Refused(field, $"{label} says this key may not {what} (HTTP {status}). Give it that permission, or check its IP allow list.");

    public static string? Text(JsonElement body, string name) => JsonRead.Text(body, name);

    private static JsonElement Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }
}
