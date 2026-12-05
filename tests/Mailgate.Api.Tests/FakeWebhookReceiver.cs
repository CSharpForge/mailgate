using System.Text.Json;
using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Api.Tests;

/// <summary>A receiver for the fake "test" provider: header X-Test-Secret must be "ok"; the body is {"kind","id","email"}.</summary>
internal sealed class FakeWebhookReceiver : IWebhookReceiver
{
    public string Provider => "test";

    public WebhookOutcome Receive(WebhookRequest request)
    {
        if (!request.Headers.TryGetValue("X-Test-Secret", out var secret) || secret != "ok")
        {
            return WebhookOutcome.Unauthorized.Instance;
        }

        try
        {
            using var doc = JsonDocument.Parse(request.Body);
            var root = doc.RootElement;
            if (root.GetProperty("kind").GetString() == "ignore")
            {
                return new WebhookOutcome.Events([]);
            }

            var kind = Enum.Parse<DeliveryEventKind>(root.GetProperty("kind").GetString()!);
            return new WebhookOutcome.Events([new DeliveryEvent(
                Provider,
                root.TryGetProperty("id", out var id) ? id.GetString() : null,
                root.TryGetProperty("email", out var email) ? email.GetString() : null,
                kind,
                "provider said so",
                null)]);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or ArgumentException or InvalidOperationException)
        {
            return WebhookOutcome.Malformed.Instance;
        }
    }
}

internal sealed class FailingDeliveryStore : IDeliveryStore
{
    public Task<DeliveryApplyResult> ApplyAsync(string provider, string providerMessageId, DeliveryState state, string? detail, DateTimeOffset at, CancellationToken ct = default) =>
        throw new InvalidOperationException("database is down");

}

internal sealed class FakeReadinessCheck(bool healthy) : IReadinessCheck
{
    public Task<bool> IsReadyAsync(CancellationToken ct = default) => Task.FromResult(healthy);
}
