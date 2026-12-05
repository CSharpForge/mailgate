using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Core.Suppression;
using Mailgate.Core.Webhooks;

namespace Mailgate.Core.Tests.Webhooks;

public class DeliveryEventProcessorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private readonly InMemoryWorkQueue _queue = new();
    private readonly InMemorySuppressionList _suppressions = new();
    private readonly DeliveryEventProcessor _processor;

    public DeliveryEventProcessorTests()
    {
        _processor = new DeliveryEventProcessor(new InMemoryDeliveryStore(_queue), _suppressions, new FakeTime(Now));
    }

    private QueuedMessage SentMessage(string provider = "brevo", string providerId = "pid-1", string to = "user@example.test")
    {
        var message = QueuedMessage.Create("site-a", new OutgoingEmail(to, "Site A", null, "Hi", null, "Hi"), Now);
        message.MarkSent(provider, Now, providerId);
        _queue.Messages.Add(message);
        return message;
    }

    private static DeliveryEvent Event(
        DeliveryEventKind kind,
        string provider = "brevo",
        string? id = "pid-1",
        string? email = "user@example.test",
        string? detail = null,
        DateTimeOffset? at = null) =>
        new(provider, id, email, kind, detail, at);

    [Fact]
    public async Task A_matching_event_sets_the_delivery_state_with_the_event_time()
    {
        var message = SentMessage();

        var summary = await _processor.ProcessAsync([Event(DeliveryEventKind.Delivered, detail: "250 OK", at: Now.AddMinutes(2))]);

        Assert.Equal(DeliveryState.Delivered, message.Delivery);
        Assert.Equal("250 OK", message.DeliveryDetail);
        Assert.Equal(Now.AddMinutes(2), message.DeliveryUpdatedAt);
        Assert.Equal(new ProcessingSummary(Events: 1, Matched: 1, Suppressed: 0), summary);
    }

    [Fact]
    public async Task An_event_without_a_time_uses_the_current_time()
    {
        var message = SentMessage();

        await _processor.ProcessAsync([Event(DeliveryEventKind.Delivered)]);

        Assert.Equal(Now, message.DeliveryUpdatedAt);
    }

    [Fact]
    public async Task The_recipient_address_is_removed_from_the_detail()
    {
        var message = SentMessage();

        await _processor.ProcessAsync([Event(DeliveryEventKind.HardBounce, detail: "550 5.1.1 <User@Example.test>: user unknown")]);

        Assert.DoesNotContain("example.test", message.DeliveryDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("user unknown", message.DeliveryDetail);
    }

    [Theory]
    [InlineData(DeliveryEventKind.HardBounce, SuppressionReason.HardBounce)]
    [InlineData(DeliveryEventKind.InvalidAddress, SuppressionReason.InvalidAddress)]
    [InlineData(DeliveryEventKind.Complaint, SuppressionReason.Complaint)]
    [InlineData(DeliveryEventKind.Unsubscribed, SuppressionReason.Unsubscribe)]
    public async Task An_event_the_policy_suppresses_lists_the_address_with_the_provider_as_source(DeliveryEventKind kind, SuppressionReason reason)
    {
        SentMessage();

        var summary = await _processor.ProcessAsync([Event(kind)]);

        var entry = await _suppressions.FindAsync("USER@example.test");
        Assert.Equal(reason, entry?.Reason);
        Assert.Equal("brevo", entry?.Source);
        Assert.Equal(Now, entry?.CreatedAt);
        Assert.Equal(1, summary.Suppressed);
    }

    [Theory]
    [InlineData(DeliveryEventKind.Delivered)]
    [InlineData(DeliveryEventKind.Deferred)]
    [InlineData(DeliveryEventKind.SoftBounce)]
    [InlineData(DeliveryEventKind.Blocked)]
    public async Task Other_events_do_not_list_the_address(DeliveryEventKind kind)
    {
        SentMessage();

        var summary = await _processor.ProcessAsync([Event(kind)]);

        Assert.Null(await _suppressions.FindAsync("user@example.test"));
        Assert.Equal(0, summary.Suppressed);
    }

    [Fact]
    public async Task A_hard_bounce_still_suppresses_when_no_message_matches_the_id_or_the_event_has_none()
    {
        var unknownId = await _processor.ProcessAsync([Event(DeliveryEventKind.HardBounce, id: "nope", email: "a@example.test")]);
        var noId = await _processor.ProcessAsync([Event(DeliveryEventKind.Complaint, id: null, email: "b@example.test")]);

        Assert.NotNull(await _suppressions.FindAsync("a@example.test"));
        Assert.NotNull(await _suppressions.FindAsync("b@example.test"));
        Assert.Equal(0, unknownId.Matched);
        Assert.Equal(0, noId.Matched);
    }

    [Fact]
    public async Task An_event_without_a_recipient_cannot_suppress_anything()
    {
        SentMessage();

        var summary = await _processor.ProcessAsync([Event(DeliveryEventKind.HardBounce, email: null)]);

        Assert.Equal(0, summary.Suppressed);
        Assert.Equal(1, summary.Matched);
    }

    [Fact]
    public async Task The_id_is_looked_up_per_provider()
    {
        var message = SentMessage(provider: "brevo", providerId: "pid-1");

        await _processor.ProcessAsync([Event(DeliveryEventKind.Delivered, provider: "resend", id: "pid-1")]);

        Assert.Null(message.Delivery);
    }

    [Fact]
    public async Task Late_and_repeated_events_are_harmless()
    {
        var message = SentMessage();
        var bounce = Event(DeliveryEventKind.HardBounce, detail: "no such user", at: Now.AddMinutes(1));
        var late = Event(DeliveryEventKind.Delivered, detail: "250 OK", at: Now.AddMinutes(2));

        await _processor.ProcessAsync([bounce, late, bounce, late]);

        Assert.Equal(DeliveryState.HardBounced, message.Delivery);
        Assert.Equal("no such user", message.DeliveryDetail);
        Assert.Equal(Now.AddMinutes(1), message.DeliveryUpdatedAt);
        Assert.NotNull(await _suppressions.FindAsync("user@example.test"));
    }

    [Fact]
    public async Task Several_events_in_one_request_are_all_processed()
    {
        var first = SentMessage(providerId: "p1", to: "a@example.test");
        var second = SentMessage(providerId: "p2", to: "b@example.test");

        var summary = await _processor.ProcessAsync(
        [
            Event(DeliveryEventKind.Delivered, id: "p1", email: "a@example.test"),
            Event(DeliveryEventKind.HardBounce, id: "p2", email: "b@example.test"),
        ]);

        Assert.Equal(DeliveryState.Delivered, first.Delivery);
        Assert.Equal(DeliveryState.HardBounced, second.Delivery);
        Assert.Equal(new ProcessingSummary(Events: 2, Matched: 2, Suppressed: 1), summary);
    }
}
