using System.Text.Json;
using Mailgate.Core.Queue;
using Mailgate.Core.Templates;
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
    private readonly InMemoryTemplateStore _templates = new();
    private readonly EmailSubmissionService _service;

    private static readonly Site SiteA = new("site-a", "Site A", "default-reply@example.test", ApiKeyAuthenticator.Hash("a"), 60, FromAddress: "support@site-a.test");
    private static readonly Site SiteB = new("site-b", "Site B", null, ApiKeyAuthenticator.Hash("b"), 60, FromAddress: "support@site-b.test");

    public EmailSubmissionServiceTests() => _service = new EmailSubmissionService(_queue, _queue, new FakeTime(Now), _suppressed, _templates);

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

    // API-016: there is no shared From address, so a site without its own cannot send (SIT-010).
    [Fact]
    public async Task A_site_without_a_from_address_is_refused_naming_from_and_nothing_is_queued()
    {
        var result = await _service.SubmitAsync(SiteA with { FromAddress = null }, Request());

        var rejected = Assert.IsType<SubmissionResult.Rejected>(result);
        Assert.Contains("Sites page", rejected.Errors["from"]);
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

    // API-017, API-018, API-020, API-021, SUP-008.
    private static SendEmailRequest ToMany() => Request() with
    {
        To = new AddressList(["user@example.test", "second@example.test"]),
        Cc = new AddressList(["copy@example.test"]),
        Bcc = new AddressList(["hidden@example.test"]),
        Attachments = [new AttachmentRequest("a.pdf", null, "QUJD")],
    };

    [Fact]
    public async Task Every_recipient_and_file_is_queued_in_request_order()
    {
        var accepted = Assert.IsType<SubmissionResult.Accepted>(await _service.SubmitAsync(SiteA, ToMany()));

        var message = Assert.Single(_queue.Messages);
        Assert.Equal(
            ["To:user@example.test", "To:second@example.test", "Cc:copy@example.test", "Bcc:hidden@example.test"],
            message.Recipients.Select(r => $"{r.Kind}:{r.Address}"));
        var file = Assert.Single(message.Email.Files);
        Assert.Equal(("a.pdf", "application/octet-stream"), (file.FileName, file.ContentType));
        Assert.Equal("ABC"u8.ToArray(), file.Content);
        Assert.Equal(accepted.Id, message.Id);
    }

    [Fact]
    public async Task Suppressed_addresses_are_left_out_and_shown_in_the_status_without_addresses()
    {
        await _suppressed.AddAsync("user@example.test", Core.Suppression.SuppressionReason.HardBounce, null, Now);
        await _suppressed.AddAsync("copy@example.test", Core.Suppression.SuppressionReason.Complaint, null, Now);

        var accepted = Assert.IsType<SubmissionResult.Accepted>(await _service.SubmitAsync(SiteA, ToMany()));

        var status = await _service.GetStatusAsync(SiteA, accepted.Id);
        Assert.Equal(
            ["To:True", "To:False", "Cc:True", "Bcc:False"],
            status!.Recipients!.Select(r => $"{r.Kind}:{r.Suppressed}"));
        Assert.Equal("second@example.test", _queue.Messages.Single().SendableEmail()!.To);
    }

    [Fact]
    public async Task The_message_is_refused_as_suppressed_only_when_no_to_address_is_left()
    {
        await _suppressed.AddAsync("user@example.test", Core.Suppression.SuppressionReason.HardBounce, null, Now);
        await _suppressed.AddAsync("second@example.test", Core.Suppression.SuppressionReason.Complaint, null, Now);

        var result = await _service.SubmitAsync(SiteA, ToMany());

        Assert.Equal(Core.Suppression.SuppressionReason.HardBounce, Assert.IsType<SubmissionResult.Suppressed>(result).Reason);
        Assert.Empty(_queue.Messages);
    }

    [Fact]
    public async Task An_invalid_request_is_reported_as_invalid_before_the_suppression_check()
    {
        await _suppressed.AddAsync("user@example.test", Core.Suppression.SuppressionReason.HardBounce, null, Now);

        var result = await _service.SubmitAsync(SiteA, Request() with { Subject = "" });

        Assert.IsType<SubmissionResult.Rejected>(result);
    }

    [Fact]
    public async Task A_second_request_with_the_same_key_returns_the_original_id_and_queues_nothing_more()
    {
        var first = (SubmissionResult.Accepted)await _service.SubmitAsync(SiteA, Request(), "key-1");

        var again = await _service.SubmitAsync(SiteA, Request() with { Subject = "A different subject" }, "key-1");

        var replay = Assert.IsType<SubmissionResult.Replayed>(again);
        Assert.Equal(first.Id, replay.Id);
        Assert.Single(_queue.Messages);
    }

    [Fact]
    public async Task The_same_key_from_another_site_is_a_different_message()
    {
        await _service.SubmitAsync(SiteA, Request(), "key-1");

        var other = await _service.SubmitAsync(SiteB, Request(), "key-1");

        Assert.IsType<SubmissionResult.Accepted>(other);
        Assert.Equal(2, _queue.Messages.Count);
    }

    [Fact]
    public async Task Requests_without_a_key_are_never_treated_as_repeats()
    {
        await _service.SubmitAsync(SiteA, Request());
        await _service.SubmitAsync(SiteA, Request());

        Assert.Equal(2, _queue.Messages.Count);
    }

    [Fact]
    public async Task A_replay_wins_over_a_later_suppression_of_the_address()
    {
        var first = (SubmissionResult.Accepted)await _service.SubmitAsync(SiteA, Request(), "key-1");
        await _suppressed.AddAsync("user@example.test", Core.Suppression.SuppressionReason.HardBounce, null, Now);

        var again = await _service.SubmitAsync(SiteA, Request(), "key-1");

        Assert.Equal(first.Id, Assert.IsType<SubmissionResult.Replayed>(again).Id);
    }

    [Fact]
    public async Task A_request_that_loses_a_race_for_the_same_key_gets_the_winners_id()
    {
        var racing = new RacingEnqueuer(_queue);
        var service = new EmailSubmissionService(racing, _queue, new FakeTime(Now), _suppressed);

        var result = await service.SubmitAsync(SiteA, Request(), "key-1");

        var replay = Assert.IsType<SubmissionResult.Replayed>(result);
        Assert.Equal(_queue.Messages.Single().Id, replay.Id);
    }

    [Fact]
    public async Task An_invalid_key_is_rejected_and_nothing_is_queued()
    {
        var result = await _service.SubmitAsync(SiteA, Request(), "bad key");

        var rejected = Assert.IsType<SubmissionResult.Rejected>(result);
        Assert.Contains("idempotencyKey", rejected.Errors.Keys);
        Assert.Empty(_queue.Messages);
    }

    /// <summary>Stores the "winner" first, then reports a duplicate, as the database does when two requests race.</summary>
    private sealed class RacingEnqueuer(InMemoryWorkQueue queue) : IMessageEnqueuer
    {
        public async Task EnqueueAsync(QueuedMessage message, CancellationToken ct = default)
        {
            var winner = QueuedMessage.Create(message.SiteId, message.Email, Now, idempotencyKey: message.IdempotencyKey);
            await queue.EnqueueAsync(winner, ct);
            throw new DuplicateIdempotencyKeyException(message.SiteId, message.IdempotencyKey!);
        }
    }


    // API-015: the message carries its site's own From address.
    [Fact]
    public async Task The_message_carries_the_sites_own_from_address()
    {
        await _service.SubmitAsync(SiteA, Request());
        await _service.SubmitAsync(SiteB, Request());

        Assert.Equal("support@site-a.test", _queue.Messages[0].Email.FromAddress);
        Assert.Equal("support@site-b.test", _queue.Messages[1].Email.FromAddress);
    }

    // TPL-005 to TPL-007: sending with a template.
    private async Task<MessageTemplate> TemplateAsync(string site = "site-a", string subject = "Welcome, {{name}}", string? html = "<p>Hi {{name}}, {{link}}</p>", string? text = "Hi {{name}}")
    {
        var template = new MessageTemplate(Guid.NewGuid(), site, "welcome", subject, html, text, Now);
        await _templates.AddAsync(template);
        return template;
    }

    private static SendEmailRequest Templated(string json = """{"name":"<Ada>","link":"https://example.test/?a=1&b=2","unused":1}""") =>
        new("user@example.test", null, null, null, null, "welcome", JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    [Fact]
    public async Task A_template_is_rendered_when_accepted_and_the_message_keeps_the_rendered_text()
    {
        var template = await TemplateAsync();

        var result = await _service.SubmitAsync(SiteA, Templated());

        Assert.IsType<SubmissionResult.Accepted>(result);
        var message = Assert.Single(_queue.Messages);
        Assert.Equal("Welcome, <Ada>", message.Email.Subject);
        Assert.Equal("<p>Hi &lt;Ada&gt;, https://example.test/?a=1&amp;b=2</p>", message.Email.HtmlBody);
        Assert.Equal("Hi <Ada>", message.Email.TextBody);

        await _templates.UpdateAsync(template with { Subject = "Changed" });
        await _templates.RemoveAsync(template.Id);
        Assert.Equal("Welcome, <Ada>", Assert.Single(_queue.Messages).Email.Subject);
    }

    [Fact]
    public async Task A_template_of_another_site_or_none_at_all_is_refused_naming_template()
    {
        await TemplateAsync(site: "site-b");

        var other = await _service.SubmitAsync(SiteA, Templated());
        var none = await _service.SubmitAsync(SiteA, Templated() with { Template = "reset" });

        Assert.Contains("template", Assert.IsType<SubmissionResult.Rejected>(other).Errors.Keys);
        Assert.Contains("No template named reset", Assert.IsType<SubmissionResult.Rejected>(none).Errors["template"]);
        Assert.Empty(_queue.Messages);
    }

    [Fact]
    public async Task Missing_values_are_refused_naming_values_and_listing_each_name()
    {
        await TemplateAsync();

        var result = await _service.SubmitAsync(SiteA, Templated("""{"other":"x"}"""));

        var error = Assert.IsType<SubmissionResult.Rejected>(result).Errors["values"];
        Assert.Contains("name, link", error);
        Assert.Empty(_queue.Messages);
    }

    [Theory]
    [InlineData("{{name}}", """{"name":"Line\nbreak","link":"x"}""")]
    [InlineData("{{name}}", """{"name":"  ","link":"x"}""")]
    [InlineData("Hi {{name}}", null)]
    public async Task A_rendered_subject_that_breaks_the_rules_is_refused_naming_values(string subject, string? json)
    {
        await TemplateAsync(subject: subject);
        json ??= "{\"name\":\"" + new string('n', 255) + "\",\"link\":\"x\"}";

        var result = await _service.SubmitAsync(SiteA, Templated(json));

        Assert.Contains("subject", Assert.IsType<SubmissionResult.Rejected>(result).Errors["values"]);
    }

    [Fact]
    public async Task A_rendered_body_that_is_blank_or_too_big_is_refused_naming_values()
    {
        await TemplateAsync(html: "{{link}}", text: "{{name}}");

        var blank = await _service.SubmitAsync(SiteA, Templated("""{"name":" ","link":""}"""));
        var big = await _service.SubmitAsync(SiteA, Templated("{\"name\":\"x\",\"link\":\"" + new string('l', 257 * 1024) + "\"}"));

        Assert.Contains("body", Assert.IsType<SubmissionResult.Rejected>(blank).Errors["values"]);
        Assert.Contains("256 KB", Assert.IsType<SubmissionResult.Rejected>(big).Errors["values"]);
        Assert.Empty(_queue.Messages);
    }
}
