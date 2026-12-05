using Mailgate.Core.Queue;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Core.Tests.Queue;
using Mailgate.Core.Tests.Rotation;

namespace Mailgate.Core.Tests.Submission;

public class EmailSubmissionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private readonly InMemoryWorkQueue _queue = new();
    private readonly InMemorySuppressionList _suppressed = new();
    private readonly EmailSubmissionService _service;

    private static readonly Site SiteA = new("site-a", "Site A", "default-reply@example.test", ApiKeyAuthenticator.Hash("a"), 60);
    private static readonly Site SiteB = new("site-b", "Site B", null, ApiKeyAuthenticator.Hash("b"), 60);

    public EmailSubmissionServiceTests() => _service = new EmailSubmissionService(_queue, _queue, new FakeTime(Now), _suppressed);

    private static SendEmailRequest Request() => new("user@example.test", "Hello", "<p>Hi</p>", "Hi", null);

    [Fact]
    public async Task A_valid_request_is_queued_for_the_site_and_its_id_returned()
    {
        var result = await _service.SubmitAsync(SiteA, Request());

        var accepted = Assert.IsType<SubmissionResult.Accepted>(result);
        var message = Assert.Single(_queue.Messages);
        Assert.Equal(accepted.Id, message.Id);
        Assert.Equal("site-a", message.SiteId);
        Assert.Equal(MessageStatus.Queued, message.Status);
        Assert.Equal(Now, message.NextAttemptAt);
        Assert.Equal("user@example.test", message.Email.To);
        Assert.Equal("Hello", message.Email.Subject);
        Assert.Equal("<p>Hi</p>", message.Email.HtmlBody);
        Assert.Equal("Hi", message.Email.TextBody);
    }

    [Fact]
    public async Task An_invalid_request_is_rejected_with_its_errors_and_nothing_is_queued()
    {
        var result = await _service.SubmitAsync(SiteA, Request() with { To = "bad" });

        var rejected = Assert.IsType<SubmissionResult.Rejected>(result);
        Assert.Contains("to", rejected.Errors.Keys);
        Assert.Empty(_queue.Messages);
    }

    [Fact]
    public async Task The_from_name_is_always_the_sites_display_name()
    {
        await _service.SubmitAsync(SiteA, Request());

        Assert.Equal("Site A", Assert.Single(_queue.Messages).Email.FromName);
    }

    [Fact]
    public async Task The_site_default_reply_to_is_used_unless_the_request_gives_one()
    {
        await _service.SubmitAsync(SiteA, Request());
        await _service.SubmitAsync(SiteA, Request() with { ReplyTo = "other@example.test" });
        await _service.SubmitAsync(SiteB, Request());

        Assert.Equal("default-reply@example.test", _queue.Messages[0].Email.ReplyTo);
        Assert.Equal("other@example.test", _queue.Messages[1].Email.ReplyTo);
        Assert.Null(_queue.Messages[2].Email.ReplyTo);
    }

    [Fact]
    public async Task A_site_can_read_the_status_of_its_own_message_without_any_content()
    {
        var accepted = (SubmissionResult.Accepted)await _service.SubmitAsync(SiteA, Request());

        var status = await _service.GetStatusAsync(SiteA, accepted.Id);

        Assert.NotNull(status);
        Assert.Equal(accepted.Id, status.Id);
        Assert.Equal(MessageStatus.Queued, status.Status);
        Assert.Equal(0, status.Attempts);
        Assert.Null(status.Provider);
        Assert.Null(status.SentAt);
        Assert.Null(status.LastError);
    }

    [Fact]
    public async Task The_status_includes_the_delivery_state_and_detail_once_a_provider_reports_them()
    {
        var accepted = (SubmissionResult.Accepted)await _service.SubmitAsync(SiteA, Request());
        var message = _queue.Messages.Single();
        message.MarkSent("brevo", Now, "abc");
        message.ApplyDelivery(Mailgate.Core.Delivery.DeliveryState.SoftBounced, "mailbox full", Now.AddMinutes(5));

        var status = await _service.GetStatusAsync(SiteA, accepted.Id);

        Assert.Equal(Mailgate.Core.Delivery.DeliveryState.SoftBounced, status!.Delivery);
        Assert.Equal("mailbox full", status.DeliveryDetail);
        Assert.Equal(Now.AddMinutes(5), status.DeliveryUpdatedAt);
    }

    [Fact]
    public async Task Another_sites_message_and_an_unknown_id_look_the_same_as_not_found()
    {
        var accepted = (SubmissionResult.Accepted)await _service.SubmitAsync(SiteA, Request());

        Assert.Null(await _service.GetStatusAsync(SiteB, accepted.Id));
        Assert.Null(await _service.GetStatusAsync(SiteA, Guid.NewGuid()));
    }

    [Fact]
    public async Task A_suppressed_recipient_is_refused_with_the_reason_and_nothing_is_queued()
    {
        await _suppressed.AddAsync("User@Example.test", Core.Suppression.SuppressionReason.Complaint, "resend", Now);

        var result = await _service.SubmitAsync(SiteA, Request());

        var suppressed = Assert.IsType<SubmissionResult.Suppressed>(result);
        Assert.Equal(Core.Suppression.SuppressionReason.Complaint, suppressed.Reason);
        Assert.Empty(_queue.Messages);
    }

    [Fact]
    public async Task An_invalid_request_is_reported_as_invalid_before_the_suppression_check()
    {
        await _suppressed.AddAsync("user@example.test", Core.Suppression.SuppressionReason.HardBounce, null, Now);

        var result = await _service.SubmitAsync(SiteA, Request() with { Subject = "" });

        Assert.IsType<SubmissionResult.Rejected>(result);
    }
}
