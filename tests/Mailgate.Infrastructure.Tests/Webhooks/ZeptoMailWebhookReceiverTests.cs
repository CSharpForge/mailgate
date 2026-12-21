using Mailgate.Core.Delivery;
using Mailgate.Core.Webhooks;
using Mailgate.Infrastructure.Providers.ZeptoMail;

namespace Mailgate.Infrastructure.Tests.Webhooks;

/// <summary>HOK-140 to HOK-143 (docs/specs/webhooks.md).</summary>
public class ZeptoMailWebhookReceiverTests
{
    private const string Secret = "not-a-real-zeptomail-webhook-secret";
    private const string RequestId = "2d6f.11d10a6c4b2b2c2b.m1.7b0c3f40-ab12-11ee-9d46-525400e3c1b1.18d0";
    private static readonly ZeptoMailWebhookReceiver Receiver = new(Secret);

    private static Dictionary<string, string> Token(string value = Secret) => new() { ["X-Webhook-Token"] = value };

    private const string EmailInfo =
        """{"email_reference":"ref-1","client_reference":"","subject":"Hi","bounce_address":"bounce@mail.example.test","from":{"address":"no-reply@mail.example.test","name":"Site A"},"to":[{"email_address":{"address":"user@example.test","name":""}}],"processed_time":"2026-12-21T05:10:00.000Z","object":"email"}""";

    /// <summary>A bounce as ZeptoMail's field descriptions give it: event_data is a list, its details a list.</summary>
    private static string Bounce(string name = "hardbounce", string eventName = "", string details = "") =>
        $$$"""
        {"event_name":{{{(eventName.Length > 0 ? eventName : $"[\"{name}\"]")}}},
         "event_message":[{"email_info":{{{EmailInfo}}},
           "event_data":[{"details":[{{{(details.Length > 0 ? details : """{"reason":"Mailbox not found","bounced_recipient":"user@example.test","time":"2026-12-21T05:11:12.000Z","diagnostic_message":"550 5.1.1 user unknown"}""")}}}],"object":"{{{name}}}"}],
           "request_id":"{{{RequestId}}}"}],
         "mailagent_key":"agent-1","webhook_request_id":"whr-1"}
        """;

    private static string Complaint(string name = "fbl_compliant") =>
        $$$"""
        {"event_name":["{{{name}}}"],
         "event_message":[{"email_info":{{{EmailInfo}}},
           "event_data":[{"details":[{"fblFrom":"fbl@isp.test","returnPath":"bounce@mail.example.test","ip":"192.0.2.1","from":"no-reply@mail.example.test","to":"user@example.test"}],"object":"fbl_complaint"}],
           "request_id":"{{{RequestId}}}"}],
         "mailagent_key":"agent-1","webhook_request_id":"whr-2"}
        """;

    [Fact]
    public void The_provider_name_is_zeptomail()
    {
        Assert.Equal("zeptomail", Receiver.Provider);
    }

    [Fact]
    public void A_missing_secret_refuses_to_build_the_receiver()
    {
        Assert.Throws<ArgumentException>(() => new ZeptoMailWebhookReceiver(" "));
    }

    // HOK-140
    [Theory]
    [InlineData("X-Webhook-Token", Secret)]
    [InlineData("x-webhook-token", Secret)]
    [InlineData("Authorization", "Bearer " + Secret)]
    public void The_shared_secret_is_accepted_in_a_header_or_as_a_bearer_token(string header, string value)
    {
        var outcome = Receiver.Receive(Hook.Request(Bounce(), new Dictionary<string, string> { [header] = value }));

        Assert.IsType<WebhookOutcome.Events>(outcome);
    }

    // HOK-140
    [Fact]
    public void The_shared_secret_is_accepted_as_the_password_of_basic_authentication()
    {
        var outcome = Receiver.Receive(Hook.Request(Bounce(), new Dictionary<string, string> { ["Authorization"] = Hook.Basic("any-user", Secret) }));

        Assert.IsType<WebhookOutcome.Events>(outcome);
    }

    // HOK-002, HOK-140
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong")]
    [InlineData(Secret + "-and-more")]
    public void A_missing_or_wrong_secret_is_unauthorized(string? value)
    {
        var headers = value is null ? new Dictionary<string, string>() : Token(value);

        Assert.IsType<WebhookOutcome.Unauthorized>(Receiver.Receive(Hook.Request(Bounce(), headers)));
    }

    // HOK-003, HOK-143
    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    public void A_verified_body_that_is_not_json_objects_is_malformed(string body)
    {
        Assert.IsType<WebhookOutcome.Malformed>(Receiver.Receive(Hook.Request(body, Token())));
    }

    // HOK-141, HOK-142, HOK-143
    [Fact]
    public void A_hard_bounce_names_the_bounced_recipient_the_request_id_the_reason_and_the_time()
    {
        var ev = Hook.Single(Receiver.Receive(Hook.Request(Bounce(), Token())));

        Assert.Equal(new DeliveryEvent(
            "zeptomail",
            RequestId,
            "user@example.test",
            DeliveryEventKind.HardBounce,
            "550 5.1.1 user unknown",
            DateTimeOffset.Parse("2026-12-21T05:11:12Z", System.Globalization.CultureInfo.InvariantCulture)), ev);
    }

    // HOK-141
    [Theory]
    [InlineData("hardbounce", DeliveryEventKind.HardBounce)]
    [InlineData("softbounce", DeliveryEventKind.SoftBounce)]
    [InlineData("email_delivered", DeliveryEventKind.Delivered)]
    [InlineData("delivered", DeliveryEventKind.Delivered)]
    public void Event_names_are_mapped(string name, DeliveryEventKind kind)
    {
        Assert.Equal(kind, Hook.Single(Receiver.Receive(Hook.Request(Bounce(name), Token()))).Kind);
    }

    // HOK-141
    [Theory]
    [InlineData("fbl_compliant")]
    [InlineData("fbl_complaint")]
    public void A_feedback_loop_report_is_a_complaint_about_its_to_address(string name)
    {
        var ev = Hook.Single(Receiver.Receive(Hook.Request(Complaint(name), Token())));

        Assert.Equal(DeliveryEventKind.Complaint, ev.Kind);
        Assert.Equal("user@example.test", ev.Email);
        Assert.Equal(RequestId, ev.ProviderMessageId);
        Assert.Equal(DateTimeOffset.Parse("2026-12-21T05:10:00Z", System.Globalization.CultureInfo.InvariantCulture), ev.OccurredAt);
    }

    // HOK-141
    [Theory]
    [InlineData("email_open")]
    [InlineData("email_link_click")]
    [InlineData("something_new")]
    public void Other_events_are_ignored(string name)
    {
        Assert.Empty(Hook.EventsOf(Receiver.Receive(Hook.Request(Bounce(name), Token()))));
    }

    // HOK-141
    [Fact]
    public void An_event_name_given_as_text_is_read_too()
    {
        Assert.Equal(DeliveryEventKind.SoftBounce, Hook.Single(Receiver.Receive(Hook.Request(Bounce("softbounce", eventName: "\"softbounce\""), Token()))).Kind);
    }

    // HOK-141
    [Fact]
    public void Without_an_event_name_the_event_datas_object_names_the_event()
    {
        var body = Bounce("hardbounce").Replace("\"event_name\":[\"hardbounce\"],", "", StringComparison.Ordinal);

        Assert.Equal(DeliveryEventKind.HardBounce, Hook.Single(Receiver.Receive(Hook.Request(body, Token()))).Kind);
    }

    // HOK-142
    [Fact]
    public void Each_detail_gives_its_own_event()
    {
        var details = """{"reason":"a","bounced_recipient":"one@example.test"},{"reason":"b","bounced_recipient":"two@example.test"}""";

        var events = Hook.EventsOf(Receiver.Receive(Hook.Request(Bounce(details: details), Token())));

        Assert.Equal(["one@example.test", "two@example.test"], events.Select(e => e.Email));
        Assert.Equal(["a", "b"], events.Select(e => e.Detail));
    }

    // HOK-142
    [Fact]
    public void Objects_in_place_of_lists_are_read_too()
    {
        var body = $$$"""
            {"event_name":"hardbounce","event_message":{"email_info":{{{EmailInfo}}},
              "event_data":{"details":{"reason":"Mailbox full","bounced_recipient":"user@example.test"},"object":"hardbounce"},
              "request_id":"{{{RequestId}}}"}}
            """;

        var ev = Hook.Single(Receiver.Receive(Hook.Request(body, Token())));

        Assert.Equal(("user@example.test", "Mailbox full", RequestId), (ev.Email, ev.Detail, ev.ProviderMessageId));
    }

    // HOK-142
    [Fact]
    public void Without_a_recipient_in_the_detail_the_only_to_address_is_used()
    {
        var ev = Hook.Single(Receiver.Receive(Hook.Request(Bounce(details: """{"reason":"Rejected"}"""), Token())));

        Assert.Equal("user@example.test", ev.Email);
    }

    // HOK-142
    [Fact]
    public void Without_a_recipient_in_the_detail_and_several_to_addresses_no_address_is_guessed()
    {
        var body = Bounce(details: """{"reason":"Rejected"}""").Replace(
            """[{"email_address":{"address":"user@example.test","name":""}}]""",
            """[{"email_address":{"address":"user@example.test"}},{"email_address":{"address":"other@example.test"}}]""",
            StringComparison.Ordinal);

        Assert.Null(Hook.Single(Receiver.Receive(Hook.Request(body, Token()))).Email);
    }

    // HOK-143
    [Fact]
    public void A_list_of_events_is_accepted()
    {
        var events = Hook.EventsOf(Receiver.Receive(Hook.Request($"[{Bounce()},{Complaint()}]", Token())));

        Assert.Equal([DeliveryEventKind.HardBounce, DeliveryEventKind.Complaint], events.Select(e => e.Kind));
    }
}
