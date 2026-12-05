using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;

namespace Mailgate.Infrastructure.Tests.Webhooks;

internal static class Hook
{
    public static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1731705121);

    public static WebhookRequest Request(string body, IEnumerable<KeyValuePair<string, string>>? headers = null, DateTimeOffset? now = null) =>
        new(new Dictionary<string, string>(headers ?? [], StringComparer.OrdinalIgnoreCase), body, now ?? Now);

    public static IReadOnlyList<DeliveryEvent> EventsOf(WebhookOutcome outcome) =>
        Assert.IsType<WebhookOutcome.Events>(outcome).Items;

    public static DeliveryEvent Single(WebhookOutcome outcome) => Assert.Single(EventsOf(outcome));

    public static string Basic(string user, string password) =>
        "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{user}:{password}"));
}
