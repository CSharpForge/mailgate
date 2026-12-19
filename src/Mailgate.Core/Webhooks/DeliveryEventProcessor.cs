using Mailgate.Core.Delivery;
using Mailgate.Core.Suppression;

namespace Mailgate.Core.Webhooks;

public sealed record ProcessingSummary(int Events, int Matched, int Suppressed);

/// <summary>Applies provider events: updates the message they are about and suppresses addresses the policy says to.</summary>
public sealed class DeliveryEventProcessor(IDeliveryStore deliveries, ISuppressionList suppressions, TimeProvider time)
{
    public async Task<ProcessingSummary> ProcessAsync(IReadOnlyList<DeliveryEvent> events, CancellationToken ct = default)
    {
        var matched = 0;
        var suppressed = 0;

        foreach (var item in events)
        {
            var at = item.OccurredAt ?? time.GetUtcNow();

            var id = ProviderMessageIds.Normalize(item.ProviderMessageId);
            if (id is not null)
            {
                var result = await deliveries.ApplyAsync(item.Provider, id, item.Email, item.Kind.ToState(), Scrub(item.Detail, item.Email), at, ct);
                if (result != DeliveryApplyResult.NotFound)
                {
                    matched++;
                }
            }

            // Suppression follows the address in the event, so it works even when no message matches the id.
            var reason = SuppressionPolicy.ReasonFor(item.Kind);
            if (reason is not null && !string.IsNullOrWhiteSpace(item.Email))
            {
                await suppressions.AddAsync(item.Email, reason.Value, item.Provider, at, ct);
                suppressed++;
            }
        }

        return new ProcessingSummary(events.Count, matched, suppressed);
    }

    private static string? Scrub(string? detail, string? email) =>
        string.IsNullOrEmpty(detail) || string.IsNullOrWhiteSpace(email)
            ? detail
            : detail.Replace(email.Trim(), "[recipient]", StringComparison.OrdinalIgnoreCase);
}
