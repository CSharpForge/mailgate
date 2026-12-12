using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.Smtp2go;

namespace Mailgate.Infrastructure.Tests.Webhooks;

public class Smtp2goWebhookReceiverTests
{
    private const string Secret = "not-a-real-smtp2go-webhook-secret";
    private static readonly Smtp2goWebhookReceiver Receiver = new(Secret);

    private static string Body(string ev, string extra = "") =>
        $$"""{"event":"{{ev}}","rcpt":"user@example.test","email_id":"1u0SwL-B9zBpi9ffUq-JAB2","time":1731705100,"sender":"no-reply@mail.example.test"{{extra}}}""";

    private static Dictionary<string, string> Bearer(string value = Secret) => new() { ["Authorization"] = "Bearer " + value };

    [Fact]
    public void The_provider_name_is_smtp2go()
    {
        Assert.Equal("smtp2go", Receiver.Provider);
    }

    [Fact]
    public void The_shared_secret_is_accepted_as_a_bearer_token_basic_password_or_token_header()
    {
        foreach (var headers in new[]
        {
            Bearer(),
            new Dictionary<string, string> { ["Authorization"] = Hook.Basic("mailgate", Secret) },
            new Dictionary<string, string> { ["X-Webhook-Token"] = Secret },
        })
        {
            Assert.IsType<WebhookOutcome.Events>(Receiver.Receive(Hook.Request(Body("delivered"), headers)));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong")]
    [InlineData("not-a-real-smtp2go-webhook-secret-and-more")]
    public void A_missing_or_wrong_secret_is_unauthorized(string? value)
    {
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Body("delivered"), value is null ? null : Bearer(value))));
        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Body("delivered"), new Dictionary<string, string> { ["Authorization"] = Hook.Basic("u", value ?? "") })));
    }

    [Theory]
    [InlineData("delivered", "", DeliveryEventKind.Delivered)]
    [InlineData("bounce", ""","bounce":"hard" """, DeliveryEventKind.HardBounce)]
    [InlineData("bounce", ""","bounce":"soft" """, DeliveryEventKind.SoftBounce)]
    [InlineData("bounce", "", DeliveryEventKind.SoftBounce)]
    [InlineData("spam", "", DeliveryEventKind.Complaint)]
    [InlineData("unsubscribe", "", DeliveryEventKind.Unsubscribed)]
    [InlineData("reject", "", DeliveryEventKind.Blocked)]
    public void Events_are_mapped_to_mailgate_kinds(string smtp2goEvent, string extra, DeliveryEventKind expected)
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request(Body(smtp2goEvent, extra), Bearer())));

        Assert.Equal(expected, item.Kind);
        Assert.Equal("smtp2go", item.Provider);
    }

    [Theory]
    [InlineData("processed")]
    [InlineData("open")]
    [InlineData("click")]
    [InlineData("resubscribe")]
    [InlineData("something_new")]
    public void Other_events_are_ignored_but_still_accepted(string smtp2goEvent)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Hook.Request(Body(smtp2goEvent), Bearer()))));
    }

    [Fact]
    public void Recipient_message_id_reason_and_time_are_read_from_the_documented_fields()
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request(Body("bounce", ""","bounce":"hard","message":"550 no such user","context":"other" """), Bearer())));

        Assert.Equal("user@example.test", item.Email);
        Assert.Equal("1u0SwL-B9zBpi9ffUq-JAB2", item.ProviderMessageId);
        Assert.Equal("550 no such user", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705100), item.OccurredAt);
    }

    [Fact]
    public void The_detail_falls_back_to_context_and_the_time_may_be_a_date()
    {
        var body = """{"event":"reject","rcpt":"user@example.test","context":"sandboxed","time":"2024-11-15T21:11:40Z"}""";

        var item = Hook.Single(Receiver.Receive(Hook.Request(body, Bearer())));

        Assert.Equal("sandboxed", item.Detail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1731705100), item.OccurredAt);
    }

    [Fact]
    public void Missing_fields_are_null()
    {
        var item = Hook.Single(Receiver.Receive(Hook.Request("""{"event":"delivered"}""", Bearer())));

        Assert.Null(item.Email);
        Assert.Null(item.ProviderMessageId);
        Assert.Null(item.Detail);
        Assert.Null(item.OccurredAt);
    }

    [Fact]
    public void An_array_of_events_is_accepted()
    {
        var body = $"[{Body("delivered")},{Body("spam")},{Body("open")}]";

        var items = Hook.EventsOf(Receiver.Receive(Hook.Request(body, Bearer())));

        Assert.Equal([DeliveryEventKind.Delivered, DeliveryEventKind.Complaint], items.Select(i => i.Kind).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("event=delivered&rcpt=user%40example.test")]
    [InlineData("42")]
    public void A_body_that_is_not_json_events_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Hook.Request(body, Bearer())));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Refuses_to_be_built_without_a_secret(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new Smtp2goWebhookReceiver(secret));

        Assert.Contains("Mailgate:Webhooks:Smtp2go:Secret", error.Message);
    }
}
