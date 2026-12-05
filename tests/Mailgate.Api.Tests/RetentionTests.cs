using Mailgate.Core.Queue;

namespace Mailgate.Api.Tests;

/// <summary>ADM-060, ADM-064, ADM-065: the clean-up job as the application runs it.</summary>
public class RetentionTests
{
    private static QueuedMessage Finished(string to, string subject, DateTimeOffset finishedAt)
    {
        var message = QueuedMessage.Create("site-a", new OutgoingEmail(to, "Name", null, subject, "<p>private body</p>", "private body"), finishedAt.AddMinutes(-1));
        message.MarkSent("test", finishedAt);
        return message;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The clean-up did not run in time.");
            await Task.Delay(25);
        }
    }

    [Fact]
    public void The_periods_default_to_seven_and_ninety_days()
    {
        var options = new RetentionOptions();

        Assert.Equal((7, 90), (options.ContentDays, options.RowDays));
        options.Validate();
    }

    [Theory]
    [InlineData("0", "90", "ContentDays")]
    [InlineData("-3", "90", "ContentDays")]
    [InlineData("7", "0", "RowDays")]
    [InlineData("30", "29", "RowDays")]
    public void A_period_below_one_or_rows_kept_for_less_than_content_stops_the_start_naming_the_setting(string content, string rows, string named)
    {
        using var factory = new MailgateFactory();
        factory.ExtraSettings["Mailgate:Retention:ContentDays"] = content;
        factory.ExtraSettings["Mailgate:Retention:RowDays"] = rows;

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains($"Mailgate:Retention:{named}", error.ToString());
    }

    [Fact]
    public async Task At_start_the_job_blanks_and_deletes_old_messages_and_logs_only_counts()
    {
        using var factory = new MailgateFactory();
        var now = DateTimeOffset.UtcNow;
        var oldEnough = Finished("blank-me@example.test", "Confirm your account SECRETSUBJECT", now.AddDays(-8));
        var tooOld = Finished("delete-me@example.test", "Old news SECRETSUBJECT", now.AddDays(-91));
        var recent = Finished("keep-me@example.test", "Hello SECRETSUBJECT", now.AddDays(-1));
        var waiting = QueuedMessage.Create("site-a", new OutgoingEmail("queued@example.test", "N", null, "Queued SECRETSUBJECT", null, "text"), now.AddDays(-200));
        factory.Queue.Messages.AddRange([oldEnough, tooOld, recent, waiting]);

        _ = factory.CreateClient();
        await WaitForAsync(() => factory.Logs.Lines.Any(l => l.Contains("Retention:")));

        Assert.Equal("", oldEnough.Email.Subject);
        Assert.Null(oldEnough.Email.HtmlBody);
        Assert.DoesNotContain(tooOld, factory.Queue.Messages);
        Assert.Contains("SECRETSUBJECT", recent.Email.Subject);
        Assert.Contains("SECRETSUBJECT", waiting.Email.Subject);
        var line = Assert.Single(factory.Logs.Lines, l => l.Contains("Retention:"));
        Assert.Contains("1", line);
        Assert.DoesNotContain("example.test", line);
        Assert.DoesNotContain("SECRETSUBJECT", string.Join('\n', factory.Logs.Lines));
        Assert.DoesNotContain("private body", string.Join('\n', factory.Logs.Lines));
    }

    [Fact]
    public async Task A_failing_clean_up_is_logged_without_content_and_does_not_stop_the_application()
    {
        using var factory = new MailgateFactory();
        factory.Queue.FailRetentionWith = new InvalidOperationException("database down");

        var client = factory.CreateClient();
        await WaitForAsync(() => factory.Logs.Lines.Any(l => l.Contains("Retention failed")));

        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        Assert.Contains(factory.Logs.Lines, l => l.Contains("Retention failed") && l.Contains("InvalidOperationException"));
    }
}
