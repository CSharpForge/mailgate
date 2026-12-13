using System.Net;
using System.Text;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Brevo;
using Mailgate.Infrastructure.Providers.Resend;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>ALR-003: a refused key or account is marked as needing the owner, so the dispatcher can alert; other failures are not.</summary>
public class ProviderAccountProblemTests
{
    private static OutgoingEmail Email() => new("user@example.test", "Site A", null, "Subject", "<p>Hi</p>", "Hi", "support@site-a.test");

    private static HttpClient Http(HttpStatusCode status, string body, string baseAddress) =>
        new(new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") })) { BaseAddress = new Uri(baseAddress) };

    [Fact]
    public async Task A_refused_key_needs_the_owner_and_a_server_error_does_not()
    {
        var refused = await new BrevoProvider(Http(HttpStatusCode.Unauthorized, """{"code":"unauthorized","message":"Key not found"}""", "https://api.brevo.com/v3/"), new BrevoOptions { ApiKey = "k" }).SendAsync(Email());
        var outage = await new BrevoProvider(Http(HttpStatusCode.ServiceUnavailable, "{}", "https://api.brevo.com/v3/"), new BrevoOptions { ApiKey = "k" }).SendAsync(Email());
        var resend = await new ResendProvider(Http(HttpStatusCode.Forbidden, """{"name":"invalid_api_key","message":"API key is invalid"}""", "https://api.resend.com/"), new ResendOptions { ApiKey = "k" }).SendAsync(Email());

        Assert.Equal((SendOutcome.TransientFailure, true), (refused.Outcome, refused.NeedsOwner));
        Assert.Equal((SendOutcome.TransientFailure, false), (outage.Outcome, outage.NeedsOwner));
        Assert.True(resend.NeedsOwner);
    }
}
