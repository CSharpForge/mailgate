using Mailgate.Core.Sites;

namespace Mailgate.Core.Tests.Sites;

public class SiteFormValidatorTests
{
    private static SiteForm Form(
        string? id = "my-site", string? name = "My Site", string? replyTo = "owner@example.test", string? rate = "60", string? networks = "", string? from = "support@my-site.test") =>
        new(id, name, replyTo, rate, networks, from);

    private static SiteFormResult Validate(SiteForm form, bool creating = true, params string[] existing) =>
        SiteFormValidator.Validate(form, creating, existing);

    [Fact]
    public void A_good_form_gives_the_cleaned_values_and_no_errors()
    {
        var result = Validate(Form(id: " my.site_1 ", name: "  My Site ", replyTo: " owner@example.test ", rate: " 25 ", networks: "192.168.0.5, 10.0.0.0/8\n fd00::/8 ;192.168.0.5"));

        Assert.Empty(result.Errors);
        Assert.Equal("my.site_1", result.Id);
        Assert.Equal("My Site", result.DisplayName);
        Assert.Equal("owner@example.test", result.ReplyTo);
        Assert.Equal(25, result.RatePerMinute);
        Assert.Equal(["192.168.0.5", "10.0.0.0/8", "fd00::/8"], result.AllowedNetworks);
    }

    [Fact]
    public void A_blank_reply_to_and_blank_networks_mean_none()
    {
        var result = Validate(Form(replyTo: "  ", networks: " \n "));

        Assert.Empty(result.Errors);
        Assert.Null(result.ReplyTo);
        Assert.Empty(result.AllowedNetworks);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("slash/id")]
    [InlineData("quote\"id")]
    [InlineData("émile")]
    public void An_id_that_is_missing_or_has_characters_other_than_letters_digits_dot_dash_underscore_is_refused(string? id)
    {
        var result = Validate(Form(id: id));

        Assert.Contains("Id", result.Errors.Keys);
    }

    [Fact]
    public void An_id_over_100_characters_is_refused_and_100_is_fine()
    {
        Assert.Contains("Id", Validate(Form(id: new string('a', 101))).Errors.Keys);
        Assert.Empty(Validate(Form(id: new string('a', 100))).Errors);
    }

    [Theory]
    [InlineData("my-site")]
    [InlineData("MY-SITE")]
    [InlineData("My-Site")]
    public void An_id_already_used_by_any_site_in_any_letter_case_is_refused(string existing)
    {
        var result = Validate(Form(id: "my-site"), creating: true, existing);

        Assert.Contains("already", result.Errors["Id"]);
    }

    [Fact]
    public void When_editing_the_id_is_not_checked_because_it_cannot_change()
    {
        var result = Validate(Form(id: "anything at all"), creating: false, "my-site");

        Assert.DoesNotContain("Id", result.Errors.Keys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    [InlineData("tab\there")]
    public void A_blank_display_name_or_one_with_control_characters_is_refused(string? name)
    {
        Assert.Contains("DisplayName", Validate(Form(name: name)).Errors.Keys);
    }

    [Fact]
    public void A_display_name_over_200_characters_is_refused_and_200_is_fine()
    {
        Assert.Contains("DisplayName", Validate(Form(name: new string('n', 201))).Errors.Keys);
        Assert.Empty(Validate(Form(name: new string('n', 200))).Errors);
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("Name <a@example.test>")]
    [InlineData("a@example.test\r\nBcc: x@example.test")]
    public void A_reply_to_that_is_not_one_plain_address_is_refused(string replyTo)
    {
        Assert.Contains("ReplyTo", Validate(Form(replyTo: replyTo)).Errors.Keys);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("100001")]
    public void A_rate_that_is_not_a_whole_number_from_1_to_100000_is_refused(string? rate)
    {
        Assert.Contains("RatePerMinute", Validate(Form(rate: rate)).Errors.Keys);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("100000")]
    public void The_limits_of_the_rate_are_accepted(string rate)
    {
        Assert.Empty(Validate(Form(rate: rate)).Errors);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/33")]
    [InlineData("192.168.0.5, banana")]
    public void A_bad_network_is_refused_and_the_message_names_the_entry(string networks)
    {
        var result = Validate(Form(networks: networks));

        Assert.Contains("AllowedNetworks", result.Errors.Keys);
        Assert.Contains(networks.Split(',').Last().Trim(), result.Errors["AllowedNetworks"]);
    }

    [Fact]
    public void More_than_50_networks_are_refused()
    {
        var many = string.Join(", ", Enumerable.Range(1, 51).Select(i => $"10.0.{i}.1"));

        Assert.Contains("AllowedNetworks", Validate(Form(networks: many)).Errors.Keys);
        Assert.Empty(Validate(Form(networks: string.Join(", ", Enumerable.Range(1, 50).Select(i => $"10.0.{i}.1")))).Errors);
    }

    [Fact]
    public void Every_problem_is_reported_at_once_each_under_its_own_field()
    {
        var result = Validate(Form(id: "bad id", name: "", replyTo: "x", rate: "0", networks: "nope"));

        Assert.Equal(["AllowedNetworks", "DisplayName", "Id", "RatePerMinute", "ReplyTo"], result.Errors.Keys.Order().ToList());
    }


    // SIT-010: a site may send from its own From address.
    [Fact]
    public void A_from_address_is_trimmed_and_kept()
    {
        var result = Validate(new SiteForm("my-site", "My Site", null, "60", "", " support@alpha-site.test "));

        Assert.Empty(result.Errors);
        Assert.Equal("support@alpha-site.test", result.FromAddress);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_or_blank_from_address_is_refused_because_there_is_no_shared_one(string? from)
    {
        var result = Validate(new SiteForm("my-site", "My Site", null, "60", "", from));

        Assert.Contains("Required", result.Errors["FromAddress"]);
        Assert.Null(result.FromAddress);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("Name <a@example.test>")]
    [InlineData("a@example.test, b@example.test")]
    [InlineData("a@exa\nmple.test")]
    public void A_from_address_that_is_not_one_plain_address_is_refused(string from)
    {
        var result = Validate(new SiteForm("my-site", "My Site", null, "60", "", from.Replace("\\n", "\n")));

        Assert.Contains("FromAddress", result.Errors.Keys);
    }

    [Fact]
    public void A_from_address_over_320_characters_is_refused()
    {
        var result = Validate(new SiteForm("my-site", "My Site", null, "60", "", new string('a', 310) + "@example.test"));

        Assert.Contains("FromAddress", result.Errors.Keys);
    }
}
