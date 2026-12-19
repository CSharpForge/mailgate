using System.Text.Json;
using Mailgate.Core.Submission;

namespace Mailgate.Core.Tests.Submission;

public class EmailRequestValidatorTests
{
    private static SendEmailRequest Valid() => new("user@example.test", "Hello", "<p>Hi</p>", "Hi", null);

    private static IReadOnlyDictionary<string, string> Check(SendEmailRequest request) =>
        EmailRequestValidator.Validate(request);

    [Fact]
    public void A_valid_request_has_no_errors()
    {
        Assert.Empty(Check(Valid()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("not-an-address")]
    [InlineData("Name <user@example.test>")]
    [InlineData("a@example.test, b@example.test")]
    [InlineData("user@example.test\r\nBcc: x@example.test")]
    [InlineData("us er@example.test")]
    public void Rejects_a_recipient_that_is_not_one_plain_address(string? to)
    {
        Assert.Contains("to", Check(Valid() with { To = to }).Keys);
    }

    [Fact]
    public void Rejects_a_recipient_longer_than_320_characters()
    {
        var to = new string('a', 310) + "@example.test";

        Assert.Contains("to", Check(Valid() with { To = to }).Keys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Line one\r\nBcc: x@example.test")]
    [InlineData("Tab\there")]
    public void Rejects_an_empty_subject_or_one_with_control_characters(string? subject)
    {
        Assert.Contains("subject", Check(Valid() with { Subject = subject }).Keys);
    }

    [Fact]
    public void Rejects_a_subject_longer_than_255_characters()
    {
        Assert.Contains("subject", Check(Valid() with { Subject = new string('s', 256) }).Keys);
        Assert.DoesNotContain("subject", Check(Valid() with { Subject = new string('s', 255) }).Keys);
    }

    [Fact]
    public void Needs_at_least_one_body()
    {
        var errors = Check(Valid() with { HtmlBody = null, TextBody = " " });

        Assert.Contains("body", errors.Keys);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Either_body_alone_is_enough(bool html, bool text)
    {
        var request = Valid() with { HtmlBody = html ? "<p>x</p>" : null, TextBody = text ? "x" : null };

        Assert.Empty(Check(request));
    }

    [Fact]
    public void Rejects_bodies_over_256_KB_counted_as_utf8()
    {
        var limit = 256 * 1024;
        var ok = Valid() with { HtmlBody = new string('a', limit), TextBody = null };
        var tooBig = Valid() with { HtmlBody = new string('a', limit), TextBody = "x" };
        var multiByte = Valid() with { HtmlBody = new string('é', limit / 2 + 1), TextBody = null }; // 2 bytes each

        Assert.Empty(Check(ok));
        Assert.Contains("body", Check(tooBig).Keys);
        Assert.Contains("body", Check(multiByte).Keys);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("Name <a@example.test>")]
    [InlineData("a@example.test\r\nBcc: x@example.test")]
    public void Rejects_an_invalid_reply_to(string replyTo)
    {
        Assert.Contains("replyTo", Check(Valid() with { ReplyTo = replyTo }).Keys);
    }

    [Fact]
    public void Accepts_a_valid_reply_to_and_reports_every_problem_at_once()
    {
        Assert.Empty(Check(Valid() with { ReplyTo = "help@example.test" }));

        var errors = Check(new SendEmailRequest("bad", "", null, null, "bad"));

        Assert.Equal(["body", "replyTo", "subject", "to"], errors.Keys.Order().ToArray());
    }

    // TPL-004: a template instead of a subject and bodies.
    private static SendEmailRequest WithTemplate(string json = """{"name":"Ada","count":3,"vip":true,"price":1.50}""") =>
        new("user@example.test", null, null, null, null, "welcome", JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    [Fact]
    public void A_template_with_string_number_and_boolean_values_is_valid_without_subject_or_body()
    {
        Assert.Empty(Check(WithTemplate()));
        Assert.Empty(Check(WithTemplate() with { Values = null }));
    }

    [Fact]
    public void Values_are_read_as_text_numbers_as_written()
    {
        var values = EmailRequestValidator.ReadValues(WithTemplate().Values, out var error);

        Assert.Null(error);
        Assert.Equal(new Dictionary<string, string> { ["name"] = "Ada", ["count"] = "3", ["vip"] = "true", ["price"] = "1.50" }, values);
    }

    [Theory]
    [InlineData("Hello", null, null)]
    [InlineData(null, "<p>x</p>", null)]
    [InlineData(null, null, "x")]
    public void A_template_with_a_subject_or_body_is_refused_naming_template(string? subject, string? html, string? text)
    {
        Assert.Contains("template", Check(WithTemplate() with { Subject = subject, HtmlBody = html, TextBody = text }).Keys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Welcome")]
    [InlineData("a b")]
    public void A_template_name_that_cannot_exist_is_refused(string name)
    {
        Assert.Contains("template", Check(WithTemplate() with { Template = name }).Keys);
    }

    [Theory]
    [InlineData("""{"name":null}""")]
    [InlineData("""{"name":{"first":"Ada"}}""")]
    [InlineData("""{"name":["Ada"]}""")]
    [InlineData("""{"first name":"Ada"}""")]
    [InlineData("""{"1st":"Ada"}""")]
    public void A_value_that_is_not_text_a_number_or_a_boolean_or_a_bad_name_is_refused_naming_values(string json)
    {
        Assert.Contains("values", Check(WithTemplate(json)).Keys);
    }

    [Fact]
    public void At_most_50_values()
    {
        var fifty = "{" + string.Join(',', Enumerable.Range(1, 50).Select(i => $"\"v{i}\":\"x\"")) + "}";
        var many = "{" + string.Join(',', Enumerable.Range(1, 51).Select(i => $"\"v{i}\":\"x\"")) + "}";

        Assert.Empty(Check(WithTemplate(fifty)));
        Assert.Contains("values", Check(WithTemplate(many)).Keys);
    }

    [Fact]
    public void Values_without_a_template_are_refused_and_the_usual_rules_still_apply()
    {
        var errors = Check(Valid() with { Values = new Dictionary<string, JsonElement>() });

        Assert.Contains("values", errors.Keys);
        Assert.Contains("subject", Check(Valid() with { Subject = null }).Keys);
    }

    // API-017: several To, CC and BCC addresses.
    private static AddressList List(params string?[] addresses) => new(addresses);

    private static string Base64(int bytes) => Convert.ToBase64String(new byte[bytes]);

    [Fact]
    public void Several_to_cc_and_bcc_addresses_are_accepted()
    {
        var request = Valid() with { To = List("a@example.test", "b@example.test"), Cc = List("c@example.test"), Bcc = List("d@example.test") };

        Assert.Empty(Check(request));
        Assert.Equal(
            ["To:a@example.test", "To:b@example.test", "Cc:c@example.test", "Bcc:d@example.test"],
            EmailRequestValidator.Recipients(request).Select(r => $"{r.Kind}:{r.Address}"));
    }

    [Fact]
    public void An_empty_to_list_is_refused()
    {
        Assert.Contains("to", Check(Valid() with { To = List() }).Keys);
    }

    [Theory]
    [InlineData("cc")]
    [InlineData("bcc")]
    public void A_cc_or_bcc_entry_that_is_not_a_plain_address_is_refused(string key)
    {
        var bad = List("ok@example.test", "Name <x@example.test>");
        var request = key == "cc" ? Valid() with { Cc = bad } : Valid() with { Bcc = bad };

        Assert.Contains(key, Check(request).Keys);
        Assert.Contains(key, Check(key == "cc" ? Valid() with { Cc = List((string?)null) } : Valid() with { Bcc = List((string?)null) }).Keys);
    }

    [Fact]
    public void An_address_given_twice_in_the_message_is_refused_ignoring_case()
    {
        Assert.Contains("cc", Check(Valid() with { Cc = List("USER@example.test") }).Keys);
        Assert.Contains("to", Check(Valid() with { To = List("a@example.test", "a@example.test") }).Keys);
    }

    [Fact]
    public void At_most_fifty_addresses_in_all()
    {
        var to = List([.. Enumerable.Range(0, 30).Select(i => $"to{i}@example.test")]);
        var fits = Valid() with { To = to, Bcc = List([.. Enumerable.Range(0, 20).Select(i => $"bcc{i}@example.test")]) };
        var tooMany = Valid() with { To = to, Bcc = List([.. Enumerable.Range(0, 21).Select(i => $"bcc{i}@example.test")]) };

        Assert.Empty(Check(fits));
        Assert.Contains("recipients", Check(tooMany).Keys);
    }

    // API-018: attachments.
    [Fact]
    public void Attachments_are_decoded_and_a_missing_content_type_becomes_octet_stream()
    {
        var request = Valid() with
        {
            Attachments = [new("report.PDF", "application/pdf", Convert.ToBase64String("%PDF"u8.ToArray())), new("data.csv", null, Base64(3))],
        };

        Assert.Empty(Check(request));
        var files = EmailRequestValidator.Attachments(request);
        Assert.Equal("%PDF"u8.ToArray(), files[0].Content);
        Assert.Equal("application/pdf", files[0].ContentType);
        Assert.Equal("application/octet-stream", files[1].ContentType);
    }

    [Theory]
    [InlineData("run.exe")]
    [InlineData("script.js")]
    [InlineData("noextension")]
    [InlineData(".pdf")]
    [InlineData("../secret.pdf")]
    [InlineData("dir\\file.pdf")]
    [InlineData("c:file.pdf")]
    [InlineData("a\nb.pdf")]
    [InlineData(" spaced.pdf")]
    [InlineData("")]
    [InlineData(null)]
    public void A_file_name_that_is_unsafe_or_not_on_the_allowed_list_is_refused(string? name)
    {
        var errors = Check(Valid() with { Attachments = [new(name, null, Base64(3))] });

        Assert.Contains("attachments", errors.Keys);
        Assert.Contains("File 1", errors["attachments"]);
    }

    [Fact]
    public void A_name_of_more_than_255_characters_is_refused()
    {
        Assert.Contains("attachments", Check(Valid() with { Attachments = [new(new string('a', 252) + ".pdf", null, Base64(3))] }).Keys);
        Assert.Empty(Check(Valid() with { Attachments = [new(new string('a', 251) + ".pdf", null, Base64(3))] }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("QUJ")]
    [InlineData(null)]
    public void Content_must_be_padded_base64_that_is_not_empty(string? content)
    {
        var errors = Check(Valid() with { Attachments = [new("a.txt", null, content)] });

        Assert.Contains("attachments", errors.Keys);
        Assert.Empty(Check(Valid() with { Attachments = [new("a.txt", null, "QUJD")] }));
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("text/plain; charset=utf-8")]
    [InlineData("text/plain\r\nX: y")]
    public void A_content_type_that_is_not_a_plain_media_type_is_refused(string type)
    {
        Assert.Contains("attachments", Check(Valid() with { Attachments = [new("a.txt", type, "QUJD")] }).Keys);
    }

    [Fact]
    public void At_most_32_files_and_10_mb_together()
    {
        var files = Enumerable.Range(0, 33).Select(i => new AttachmentRequest($"f{i}.txt", null, "QUJD")).ToList();
        Assert.Contains("attachments", Check(Valid() with { Attachments = files }).Keys);
        Assert.Empty(Check(Valid() with { Attachments = files.Take(32).ToList() }));

        var half = MessageLimits.MaxAttachmentBytes / 2;
        Assert.Empty(Check(Valid() with { Attachments = [new("a.zip", null, Base64(half)), new("b.zip", null, Base64(half))] }));
        Assert.Contains("attachments", Check(Valid() with { Attachments = [new("a.zip", null, Base64(half)), new("b.zip", null, Base64(half + 1))] }).Keys);
    }

    [Fact]
    public void To_reads_one_address_or_an_array_from_json()
    {
        var one = JsonSerializer.Deserialize<SendEmailRequest>("""{"to":"a@example.test"}""", JsonSerializerOptions.Web)!;
        var many = JsonSerializer.Deserialize<SendEmailRequest>("""{"to":["a@example.test","b@example.test"],"cc":"c@example.test","bcc":[]}""", JsonSerializerOptions.Web)!;

        Assert.Equal(["a@example.test"], one.To!);
        Assert.Equal(["a@example.test", "b@example.test"], many.To!);
        Assert.Equal(["c@example.test"], many.Cc!);
        Assert.Empty(many.Bcc!);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SendEmailRequest>("""{"to":[1]}""", JsonSerializerOptions.Web));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SendEmailRequest>("""{"to":{"a":1}}""", JsonSerializerOptions.Web));
    }
}
