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
}
