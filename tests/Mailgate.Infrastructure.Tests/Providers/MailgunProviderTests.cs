using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mailgate.Core.Queue;
using Mailgate.Infrastructure.Providers.Mailgun;

namespace Mailgate.Infrastructure.Tests.Providers;

public partial class MailgunProviderTests
{
    private const string ApiKey = "not-a-real-mailgun-key-for-tests";
    private const string Domain = "mail.example.test";
    private const string Sender = "no-reply@mail.example.test";
    private const string Success = """{"id":"<20261212101010.1.ABCDEF@mail.example.test>","message":"Queued. Thank you."}""";

    private static OutgoingEmail Email(string? html = "<p>Hi</p>", string? text = "Hi", string? replyTo = "reply@example.test", string fromName = "Site A") =>
        new("user@example.test", fromName, replyTo, "Secret subject", html, text);

    private static MailgunProvider Build(FakeHttpHandler handler, string apiKey = ApiKey, string domain = Domain, string sender = Sender) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.mailgun.net/") }, new MailgunOptions { ApiKey = apiKey, Domain = domain, SenderAddress = sender });

    private static (MailgunProvider Provider, FakeHttpHandler Handler) Create(HttpStatusCode status = HttpStatusCode.OK, string body = Success)
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        return (Build(handler), handler);
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { message });

    /// <summary>The fields of the recorded multipart body, by name.</summary>
    private static Dictionary<string, string> Fields(FakeHttpHandler handler)
    {
        var body = handler.Bodies.Single();
        var boundary = body[..body.IndexOf("\r\n", StringComparison.Ordinal)];
        var fields = new Dictionary<string, string>();
        foreach (var part in body.Split(boundary).Skip(1))
        {
            var split = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (split < 0)
            {
                continue;
            }

            var name = NamePattern().Match(part[..split]).Groups[1].Value;
            var value = part[(split + 4)..];
            fields.Add(name, value.EndsWith("\r\n", StringComparison.Ordinal) ? value[..^2] : value);
        }

        return fields;
    }

    [GeneratedRegex("name=\"?([^\";\\r\\n]+)\"?")]
    private static partial Regex NamePattern();

    [Fact]
    public async Task Posts_the_message_as_a_form_with_basic_authentication()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.mailgun.net/v3/mail.example.test/messages", request.RequestUri?.ToString());
        Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
        Assert.Equal($"api:{ApiKey}", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
        var fields = Fields(handler);
        Assert.Equal($"Site A <{Sender}>", fields["from"]);
        Assert.Equal("user@example.test", fields["to"]);
        Assert.Equal("Secret subject", fields["subject"]);
        Assert.Equal("<p>Hi</p>", fields["html"]);
        Assert.Equal("Hi", fields["text"]);
        Assert.Equal("reply@example.test", fields["h:Reply-To"]);
    }

    [Fact]
    public async Task Leaves_out_what_is_not_there()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(html: null, replyTo: null));

        var fields = Fields(handler);
        Assert.False(fields.ContainsKey("html"));
        Assert.False(fields.ContainsKey("h:Reply-To"));
        Assert.Equal("Hi", fields["text"]);
    }

    [Theory]
    [InlineData("Site A", "Site A <no-reply@mail.example.test>")]
    [InlineData("Bob's Café & Co.", "Bob's Café & Co. <no-reply@mail.example.test>")]
    [InlineData("Evil\" <x@evil.test>, Other", "Evil xevil.test Other <no-reply@mail.example.test>")]
    [InlineData("<>\"", "no-reply@mail.example.test")]
    [InlineData("   ", "no-reply@mail.example.test")]
    public async Task The_display_name_is_reduced_to_safe_characters(string name, string expectedFrom)
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email(fromName: name));

        Assert.Equal(expectedFrom, Fields(handler)["from"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task Success_statuses_are_reported_as_sent(HttpStatusCode status)
    {
        var (provider, _) = Create(status);

        Assert.Equal(SendOutcome.Sent, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(420)]
    public async Task Rate_limits_are_temporary_failures_not_a_used_up_quota(int status)
    {
        var (provider, _) = Create((HttpStatusCode)status, Error("Too many requests"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Forbidden")]
    [InlineData(HttpStatusCode.Forbidden, "Domain mail.example.test is not allowed to send")]
    public async Task Key_account_and_domain_problems_are_temporary_so_messages_wait_for_the_owner(HttpStatusCode status, string message)
    {
        var (provider, _) = Create(status, Error(message));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.TransientFailure, result.Outcome);
        Assert.Contains("API key or account", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task Other_client_errors_are_permanent_failures_naming_the_status_and_message(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("'to' parameter is not a valid address"));

        var result = await provider.SendAsync(Email());

        Assert.Equal(SendOutcome.PermanentFailure, result.Outcome);
        Assert.Contains("HTTP " + (int)status, result.Detail);
        Assert.Contains("not a valid address", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Timeouts_conflicts_and_server_errors_are_temporary_failures(HttpStatusCode status)
    {
        var (provider, _) = Create(status, Error("server error"));

        Assert.Equal(SendOutcome.TransientFailure, (await provider.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_network_error_or_a_timeout_is_a_temporary_failure()
    {
        var network = Build(new FakeHttpHandler((_, _) => throw new HttpRequestException("reset")));
        var timeout = Build(new FakeHttpHandler((_, _) => throw new TaskCanceledException("timed out")));

        Assert.Equal(SendOutcome.TransientFailure, (await network.SendAsync(Email())).Outcome);
        Assert.Equal(SendOutcome.TransientFailure, (await timeout.SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task Cancellation_requested_by_the_caller_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        var provider = Build(new FakeHttpHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SendAsync(Email(), cts.Token));
    }

    [Fact]
    public async Task Failure_details_never_contain_the_recipient_reply_to_subject_body_or_api_key()
    {
        var message = $"Bad address user@example.test or reply@example.test for 'Secret subject' key {ApiKey} body <p>Hi</p>";
        var (provider, _) = Create(HttpStatusCode.BadRequest, Error(message));

        var result = await provider.SendAsync(Email());

        foreach (var secret in new[] { "user@example.test", "reply@example.test", "Secret subject", ApiKey, "<p>Hi</p>" })
        {
            Assert.DoesNotContain(secret, result.Detail);
        }

        Assert.True(result.Detail!.Length <= 260);
    }

    [Theory]
    [InlineData("", Domain, Sender, "Mailgun API key")]
    [InlineData("  ", Domain, Sender, "Mailgun API key")]
    [InlineData(ApiKey, "", Sender, "Mailgun sending domain")]
    [InlineData(ApiKey, "mail.example.test/../v4", Sender, "Mailgun sending domain")]
    [InlineData(ApiKey, "mail example.test", Sender, "Mailgun sending domain")]
    [InlineData(ApiKey, "mail.example.test?x=1", Sender, "Mailgun sending domain")]
    [InlineData(ApiKey, ".example.test", Sender, "Mailgun sending domain")]
    [InlineData(ApiKey, Domain, "", "From address")]
    [InlineData(ApiKey, Domain, "Name <a@example.test>", "From address")]
    public void Refuses_to_be_built_without_a_key_a_plain_domain_or_a_good_sender_address(string apiKey, string domain, string sender, string setting)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(new FakeHttpHandler((_, _) => new HttpResponseMessage()), apiKey, domain, sender));

        Assert.Contains(setting, error.Message);
    }

    [Theory]
    [InlineData(null, "https://api.mailgun.net/")]
    [InlineData("", "https://api.mailgun.net/")]
    [InlineData("US", "https://api.mailgun.net/")]
    [InlineData("us", "https://api.mailgun.net/")]
    [InlineData("EU", "https://api.eu.mailgun.net/")]
    [InlineData("eu", "https://api.eu.mailgun.net/")]
    public void The_region_picks_the_base_address(string? region, string expected)
    {
        Assert.Equal(new Uri(expected), MailgunOptions.BaseAddressFor(region));
    }

    [Theory]
    [InlineData("AU")]
    [InlineData("europe")]
    [InlineData("https://evil.test/")]
    public void Any_other_region_is_refused_naming_the_setting(string region)
    {
        var error = Assert.Throws<ArgumentException>(() => MailgunOptions.BaseAddressFor(region));

        Assert.Contains("Mailgun region", error.Message);
    }

    [Theory]
    [InlineData(Success, "20261212101010.1.ABCDEF@mail.example.test")]
    [InlineData("""{"id":"20261212101010.1.ABCDEF@mail.example.test"}""", "20261212101010.1.ABCDEF@mail.example.test")]
    public async Task A_success_returns_the_id_without_angle_brackets(string body, string expected)
    {
        var (provider, _) = Create(HttpStatusCode.OK, body);

        Assert.Equal(expected, (await provider.SendAsync(Email())).ProviderMessageId);
    }


    // PRV-018: a message with its own From address (its site's, SIT-010) is sent from it instead of the shared one.
    private const string Own = "support@own-domain.test";

    [Fact]
    public async Task Sends_from_the_messages_own_from_address_when_it_has_one()
    {
        var (provider, handler) = Create();

        await provider.SendAsync(Email() with { FromAddress = Own });

        Assert.Equal($"Site A <{Own}>", Fields(handler)["from"]);
    }
}
