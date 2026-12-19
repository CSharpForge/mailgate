using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Mailgate.Core.Tests.Rotation;

namespace Mailgate.Core.Tests.Queue;

public class MessageDispatcherTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly RetryPolicy Retry = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30), maxAttempts: 3);

    private readonly FakeTime _time = new(Start);
    private readonly InMemoryWorkQueue _queue = new();
    private readonly InMemoryUsageStore _usage = new();
    private readonly InMemorySuppressionList _suppressed = new();

    private MessageDispatcher Create(IReadOnlyList<ProviderDefinition> rotation, params IEmailProvider[] adapters) =>
        new(_queue, new ProviderSelector(rotation, _usage, _time), adapters, Retry, _time, _suppressed);

    private static ProviderDefinition Daily(string name, int limit) =>
        new(name, new QuotaPolicy(limit, QuotaWindow.Daily));

    private QueuedMessage Enqueue(DateTimeOffset? due = null)
    {
        var message = QueuedMessage.Create(
            "site-a",
            new OutgoingEmail("user@example.test", "Site A", null, "Hello", "<p>Hi</p>", "Hi"),
            _time.GetUtcNow(),
            due);
        _queue.Messages.Add(message);
        return message;
    }

    [Fact]
    public async Task Does_nothing_when_no_message_is_due()
    {
        Enqueue(due: Start.AddHours(1));
        var brevo = new ScriptedProvider("brevo");
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Idle, result);
        Assert.Empty(brevo.Received);
    }

    [Fact]
    public async Task Sends_a_due_message_through_the_chosen_provider_and_records_the_usage()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo");
        var dispatcher = Create([Daily("brevo", 1), Daily("mailjet", 1)], brevo, new ScriptedProvider("mailjet"));

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Sent, result);
        Assert.Equal(MessageStatus.Sent, message.Status);
        Assert.Equal("brevo", message.Provider);
        Assert.Equal(Start, message.SentAt);
        Assert.Equal("Hello", Assert.Single(brevo.Received).Subject);

        // brevo's single free message is now used up, so the next message goes to mailjet
        var second = Enqueue();
        await dispatcher.ProcessNextAsync();
        Assert.Equal("mailjet", second.Provider);
    }

    [Fact]
    public async Task The_provider_message_id_is_saved_in_normalised_form_and_a_missing_id_is_fine()
    {
        var withId = Enqueue();
        var withoutId = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.Sent("<201798300811.5787683@relay.domain.com>"), SendResult.Sent());
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        await dispatcher.ProcessNextAsync();
        await dispatcher.ProcessNextAsync();

        Assert.Equal("201798300811.5787683@relay.domain.com", withId.ProviderMessageId);
        Assert.Equal(MessageStatus.Sent, withoutId.Status);
        Assert.Null(withoutId.ProviderMessageId);
    }

    [Fact]
    public async Task Tries_the_next_provider_when_one_reports_a_quota_error_without_using_an_attempt()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.QuotaExceeded());
        var mailjet = new ScriptedProvider("mailjet");
        var dispatcher = Create([Daily("brevo", 300), Daily("mailjet", 200)], brevo, mailjet);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Sent, result);
        Assert.Equal("mailjet", message.Provider);
        Assert.Equal(0, message.Attempts);

        // brevo stays skipped for the next message
        var second = Enqueue();
        await dispatcher.ProcessNextAsync();
        Assert.Equal("mailjet", second.Provider);
        Assert.Single(brevo.Received);
    }

    [Fact]
    public async Task Keeps_the_message_queued_until_the_next_reset_when_every_provider_is_used_up()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.QuotaExceeded());
        var dispatcher = Create([Daily("brevo", 300)], brevo);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.WaitingForQuota, result);
        Assert.Equal(MessageStatus.Queued, message.Status);
        Assert.Equal(0, message.Attempts);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero), message.NextAttemptAt);
    }

    [Fact]
    public async Task Sends_the_waiting_message_after_the_quota_resets()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.QuotaExceeded());
        var dispatcher = Create([Daily("brevo", 300)], brevo);
        await dispatcher.ProcessNextAsync();

        _time.Set(new DateTimeOffset(2026, 12, 5, 0, 0, 1, TimeSpan.Zero));
        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Sent, result);
        Assert.Equal(MessageStatus.Sent, message.Status);
    }

    [Fact]
    public async Task A_temporary_failure_adds_an_attempt_and_reschedules_with_the_retry_delay()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.TransientFailure("timeout"));
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Retrying, result);
        Assert.Equal(MessageStatus.Queued, message.Status);
        Assert.Equal(1, message.Attempts);
        Assert.Equal(Start.AddMinutes(1), message.NextAttemptAt);
        Assert.Equal("timeout", message.LastError);
    }

    [Fact]
    public async Task The_delay_grows_with_each_failed_attempt()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.TransientFailure("t1"), SendResult.TransientFailure("t2"));
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        await dispatcher.ProcessNextAsync();
        _time.Set(message.NextAttemptAt);
        await dispatcher.ProcessNextAsync();

        Assert.Equal(2, message.Attempts);
        Assert.Equal(_time.GetUtcNow().AddMinutes(2), message.NextAttemptAt);
    }

    [Fact]
    public async Task Fails_the_message_when_a_temporary_failure_uses_the_last_attempt()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider(
            "brevo",
            SendResult.TransientFailure("t1"),
            SendResult.TransientFailure("t2"),
            SendResult.TransientFailure("t3"));
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        await dispatcher.ProcessNextAsync();
        _time.Set(message.NextAttemptAt);
        await dispatcher.ProcessNextAsync();
        _time.Set(message.NextAttemptAt);
        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Failed, result);
        Assert.Equal(MessageStatus.Failed, message.Status);
        Assert.Equal(3, message.Attempts);
        Assert.Equal("t3", message.LastError);
    }

    [Fact]
    public async Task A_permanent_failure_fails_the_message_immediately()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo", SendResult.PermanentFailure("invalid recipient"));
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Failed, result);
        Assert.Equal(MessageStatus.Failed, message.Status);
        Assert.Equal("invalid recipient", message.LastError);
    }

    [Fact]
    public async Task An_exception_from_a_provider_is_a_temporary_failure()
    {
        var message = Enqueue();
        var brevo = new ScriptedProvider("brevo") { ThrowInstead = new HttpRequestException("connection reset") };
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Retrying, result);
        Assert.Equal(1, message.Attempts);
        Assert.Contains("HttpRequestException", message.LastError);
    }

    [Fact]
    public async Task A_provider_timeout_is_a_temporary_failure_but_a_shutdown_is_not_swallowed()
    {
        var message = Enqueue();
        var timedOut = new ScriptedProvider("brevo") { ThrowInstead = new TaskCanceledException("timed out") };
        var dispatcher = Create([Daily("brevo", 5)], timedOut);

        Assert.Equal(DispatchResult.Retrying, await dispatcher.ProcessNextAsync());
        Assert.Equal(1, message.Attempts);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _time.Set(message.NextAttemptAt);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.ProcessNextAsync(cts.Token));
    }

    [Fact]
    public async Task Only_successful_sends_count_against_the_quota()
    {
        Enqueue();
        Enqueue();
        var brevo = new ScriptedProvider(
            "brevo",
            SendResult.TransientFailure("t1"),
            SendResult.PermanentFailure("bad"));
        var dispatcher = Create([Daily("brevo", 1)], brevo);

        await dispatcher.ProcessNextAsync(); // transient
        await dispatcher.ProcessNextAsync(); // permanent (the other message)

        // brevo's single free message is still unused, so a new message can be sent
        var third = Enqueue();
        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Sent, result);
        Assert.Equal(MessageStatus.Sent, third.Status);
    }

    [Fact]
    public async Task Fails_loudly_when_rotation_selects_a_provider_with_no_adapter()
    {
        Enqueue();
        var dispatcher = Create([Daily("brevo", 5)]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.ProcessNextAsync());
    }

    [Fact]
    public async Task A_suppressed_recipient_is_not_sent_to_uses_no_quota_and_ends_as_suppressed_with_the_reason()
    {
        var message = Enqueue();
        await _suppressed.AddAsync("USER@example.test", Core.Suppression.SuppressionReason.HardBounce, "brevo", Start);
        var brevo = new ScriptedProvider("brevo");
        var dispatcher = Create([Daily("brevo", 1)], brevo);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.Suppressed, result);
        Assert.Equal(MessageStatus.Suppressed, message.Status);
        Assert.Contains("HardBounce", message.LastError);
        Assert.Empty(brevo.Received);

        // the single free message of brevo is still unused
        var next = Enqueue();
        _suppressed.Clear();
        Assert.Equal(DispatchResult.Sent, await dispatcher.ProcessNextAsync());
        Assert.Equal("brevo", next.Provider);
    }

    [Fact]
    public async Task With_no_provider_set_up_a_message_waits_a_minute_without_counting_an_attempt()
    {
        var message = Enqueue();
        var dispatcher = Create([]);

        var result = await dispatcher.ProcessNextAsync();

        Assert.Equal(DispatchResult.WaitingForProvider, result);
        Assert.Equal(MessageStatus.Queued, message.Status);
        Assert.Equal(0, message.Attempts);
        Assert.Equal(Start.AddMinutes(1), message.NextAttemptAt);
        Assert.Equal(MessageDispatcher.NoProviderNote, message.LastError);
    }


    // ROT-015, ROT-016 through the dispatcher: rotation is asked for the message's own From address.
    [Fact]
    public async Task A_message_goes_only_to_a_provider_that_may_send_for_its_domain_and_otherwise_waits_without_an_attempt()
    {
        var store = new Mailgate.TestSupport.InMemoryProviderStore();
        var limit = new QuotaPolicy(100, QuotaWindow.Daily);
        var values = new Dictionary<string, string> { ["ApiKey"] = "k", ["Region"] = "US" };
        await store.AddAsync(new Mailgate.Core.Providers.ProviderSettings("alpha", limit, values, null, ["alpha-site.test"]));
        var alpha = new Mailgate.TestSupport.FakeProviderAdapter("alpha");
        var roster = new Mailgate.Core.Providers.ProviderRoster(store, [alpha]);
        await roster.RefreshAsync();
        var dispatcher = new MessageDispatcher(
            _queue, new Mailgate.Core.Providers.RosterProviderSelector(roster, _usage, _time), roster, Retry, _time, _suppressed);

        var alphaMessage = QueuedMessage.Create(
            "alpha", new OutgoingEmail("user@example.test", "Alpha Site", null, "Hi", null, "Hi", "support@alpha-site.test"), Start);
        var betaMessage = QueuedMessage.Create(
            "beta-site", new OutgoingEmail("user@example.test", "Beta Site", null, "Hi", null, "Hi", "no-reply@beta-site.test"), Start);
        _queue.Messages.Add(alphaMessage);
        _queue.Messages.Add(betaMessage);

        Assert.Equal(DispatchResult.Sent, await dispatcher.ProcessNextAsync());
        Assert.Equal(DispatchResult.WaitingForProvider, await dispatcher.ProcessNextAsync());

        Assert.Equal("alpha", alphaMessage.Provider);
        Assert.Equal("support@alpha-site.test", Assert.Single(alpha.Sender.Received).FromAddress);
        Assert.Equal(MessageStatus.Queued, betaMessage.Status);
        Assert.Equal(0, betaMessage.Attempts);
        Assert.Equal(Start + MessageDispatcher.NoProviderDelay, betaMessage.NextAttemptAt);
    }

    // QUE-033, ROT-017, SUP-008, DLV-009: a message with several recipients.
    private QueuedMessage EnqueueMany()
    {
        var message = QueuedMessage.Create(
            "site-a",
            new OutgoingEmail(
                "user@example.test",
                "Site A",
                null,
                "Hello",
                null,
                "Hi",
                null,
                [new Recipient("two@example.test", RecipientKind.To), new Recipient("copy@example.test", RecipientKind.Cc)],
                [new EmailAttachment("a.pdf", "application/pdf", [1])]),
            _time.GetUtcNow());
        _queue.Messages.Add(message);
        return message;
    }

    [Fact]
    public async Task Every_recipient_and_file_is_sent_and_each_recipient_counts_against_the_quota()
    {
        var message = EnqueueMany();
        var brevo = new ScriptedProvider("brevo");
        var mailjet = new ScriptedProvider("mailjet");
        var dispatcher = Create([Daily("brevo", 2), Daily("mailjet", 3)], brevo, mailjet);

        Assert.Equal(DispatchResult.Sent, await dispatcher.ProcessNextAsync());

        // Brevo has room for 2 of the 3 recipients, so the message goes to Mailjet whole.
        Assert.Empty(brevo.Received);
        var sent = Assert.Single(mailjet.Received);
        Assert.Equal(3, sent.AllRecipients.Count);
        Assert.Single(sent.Files);
        Assert.Equal("mailjet", message.Provider);
        Assert.Equal(3, await _usage.GetCountAsync("mailjet", new DateTimeOffset(Start.Date, TimeSpan.Zero)));
    }

    [Fact]
    public async Task A_recipient_suppressed_after_queuing_is_left_out_and_not_counted()
    {
        var message = EnqueueMany();
        await _suppressed.AddAsync("copy@example.test", Core.Suppression.SuppressionReason.Complaint, null, Start);
        var brevo = new ScriptedProvider("brevo");
        var dispatcher = Create([Daily("brevo", 5)], brevo);

        Assert.Equal(DispatchResult.Sent, await dispatcher.ProcessNextAsync());

        Assert.Equal(["user@example.test", "two@example.test"], Assert.Single(brevo.Received).AllRecipients.Select(r => r.Address));
        Assert.True(message.Recipients[2].Suppressed);
        Assert.Equal(2, await _usage.GetCountAsync("brevo", new DateTimeOffset(Start.Date, TimeSpan.Zero)));
    }

    [Fact]
    public async Task The_message_ends_as_suppressed_when_no_to_address_is_left()
    {
        var message = EnqueueMany();
        await _suppressed.AddAsync("user@example.test", Core.Suppression.SuppressionReason.HardBounce, null, Start);
        await _suppressed.AddAsync("two@example.test", Core.Suppression.SuppressionReason.HardBounce, null, Start);
        var brevo = new ScriptedProvider("brevo");

        Assert.Equal(DispatchResult.Suppressed, await Create([Daily("brevo", 5)], brevo).ProcessNextAsync());

        Assert.Equal(MessageStatus.Suppressed, message.Status);
        Assert.Empty(brevo.Received);
        Assert.Equal(0, await _usage.GetCountAsync("brevo", new DateTimeOffset(Start.Date, TimeSpan.Zero)));
    }

    [Fact]
    public async Task The_id_a_provider_gives_each_recipient_is_saved_with_it()
    {
        var message = EnqueueMany();
        var mailjet = new ScriptedProvider(
            "mailjet",
            SendResult.Sent("10") with { RecipientIds = new Dictionary<string, string> { ["two@example.test"] = "20", ["copy@example.test"] = "30" } });

        await Create([Daily("mailjet", 5)], mailjet).ProcessNextAsync();

        Assert.Equal(["10", "20", "30"], message.Recipients.Select(r => r.ProviderMessageId));
    }

    [Fact]
    public async Task A_message_larger_than_every_providers_limit_waits_and_names_no_reset_time()
    {
        var message = EnqueueMany();
        var dispatcher = Create([Daily("brevo", 2)], new ScriptedProvider("brevo"));

        Assert.Equal(DispatchResult.WaitingForProvider, await dispatcher.ProcessNextAsync());

        Assert.Equal(MessageStatus.Queued, message.Status);
    }
}
