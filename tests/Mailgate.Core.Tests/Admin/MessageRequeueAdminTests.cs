using Mailgate.Core.Admin;
using Mailgate.Core.Queue;

namespace Mailgate.Core.Tests.Admin;

/// <summary>ADM-075 and ADM-076: sending failed messages again from the message log.</summary>
public class MessageRequeueAdminTests
{
    private const string Caller = "10.0.0.5";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly RecordingRequeue _store = new();
    private readonly InMemoryAuditLog _audit = new();

    private MessageRequeueAdmin Admin() => new(_store, _audit, new FakeTime(Now));

    [Fact]
    public async Task Sending_one_again_puts_it_back_and_is_audited_with_its_id()
    {
        var id = Guid.NewGuid();
        _store.Requeueable.Add(id);

        var result = await Admin().RequeueAsync(id, Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.Count);
        Assert.Equal([(id, Now)], _store.Single);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("message.requeued", id.ToString(), Caller), (entry.Action, entry.Target, entry.Address));
    }

    [Fact]
    public async Task A_message_that_cannot_be_sent_again_changes_nothing_and_is_not_audited()
    {
        var result = await Admin().RequeueAsync(Guid.NewGuid(), Caller);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Sending_all_again_needs_the_confirmation()
    {
        var result = await Admin().RequeueFailedAsync(new MessageLogQuery(Status: MessageStatus.Failed), confirmed: false, Caller);

        Assert.False(result.Succeeded);
        Assert.Contains("confirm", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_store.Bulk);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Sending_all_again_takes_only_failed_ones_matching_the_filters_at_most_500_and_is_audited_once()
    {
        _store.BulkCount = 37;
        var query = new MessageLogQuery(SiteId: "shop", Status: MessageStatus.Sent, Recipient: "a@example.test");

        var result = await Admin().RequeueFailedAsync(query, confirmed: true, Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(37, result.Count);
        var (asked, max, at) = Assert.Single(_store.Bulk);
        Assert.Equal(query with { Status = MessageStatus.Failed }, asked);
        Assert.Equal((MessageRequeueAdmin.MaxAtOnce, Now), (max, at));
        Assert.Equal(500, MessageRequeueAdmin.MaxAtOnce);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("message.requeued-bulk", "37", Caller), (entry.Action, entry.Target, entry.Address));
    }

    [Fact]
    public async Task Sending_all_again_when_nothing_matches_says_so_and_is_not_audited()
    {
        var result = await Admin().RequeueFailedAsync(new MessageLogQuery(), confirmed: true, Caller);

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.Count);
        Assert.Empty(_audit.Entries);
    }

    private sealed class RecordingRequeue : IMessageRequeue
    {
        public HashSet<Guid> Requeueable { get; } = [];

        public List<(Guid Id, DateTimeOffset At)> Single { get; } = [];

        public List<(MessageLogQuery Query, int Max, DateTimeOffset At)> Bulk { get; } = [];

        public int BulkCount { get; set; }

        public Task<bool> RequeueAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
        {
            if (!Requeueable.Remove(id))
            {
                return Task.FromResult(false);
            }

            Single.Add((id, now));
            return Task.FromResult(true);
        }

        public Task<int> RequeueFailedAsync(MessageLogQuery query, int max, DateTimeOffset now, CancellationToken ct = default)
        {
            Bulk.Add((query, max, now));
            return Task.FromResult(BulkCount);
        }
    }
}
