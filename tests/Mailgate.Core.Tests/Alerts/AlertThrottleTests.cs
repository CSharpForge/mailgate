using Mailgate.Core.Alerts;

namespace Mailgate.Core.Tests.Alerts;

/// <summary>ALR-006: one post per subject per hour, with the repeats counted on the next post.</summary>
public class AlertThrottleTests
{
    [Fact]
    public void A_subject_is_posted_once_an_hour_and_the_repeats_are_counted_on_the_next_post()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var throttle = new AlertThrottle(time, AlertThrottle.DefaultWindow);

        Assert.Equal(new AlertDecision(true, 0), throttle.Consider("failed:site-a:brevo"));
        time.Set(time.GetUtcNow().AddMinutes(10));
        Assert.False(throttle.Consider("failed:site-a:brevo").Post);
        Assert.False(throttle.Consider("failed:site-a:brevo").Post);
        Assert.True(throttle.Consider("account:brevo").Post);

        time.Set(time.GetUtcNow().AddMinutes(50));
        Assert.Equal(new AlertDecision(true, 2), throttle.Consider("failed:site-a:brevo"));
        Assert.False(throttle.Consider("failed:site-a:brevo").Post);
    }
}
