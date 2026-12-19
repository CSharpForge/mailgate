using Mailgate.Core.Templates;

namespace Mailgate.Core.Tests.Templates;

/// <summary>TPL-002, TPL-003: placeholders and how values are put in.</summary>
public class TemplateRendererTests
{
    private static readonly Dictionary<string, string> Values = new()
    {
        ["name"] = "Ada <b>&amp;</b> \"Lovelace\"",
        ["link"] = "https://example.test/reset?a=1&b=2",
        ["_x1"] = "X",
    };

    [Theory]
    [InlineData("Hi {{name}}!", "Hi Ada <b>&amp;</b> \"Lovelace\"!")]
    [InlineData("Hi {{ name }}, {{name}}", "Hi Ada <b>&amp;</b> \"Lovelace\", Ada <b>&amp;</b> \"Lovelace\"")]
    [InlineData("{{_x1}}{{_x1}}", "XX")]
    [InlineData("No placeholders { } {single} here", "No placeholders { } {single} here")]
    [InlineData("  spaced\r\n{{link}}\t", "  spaced\r\nhttps://example.test/reset?a=1&b=2\t")]
    public void Text_gets_each_value_as_given_and_keeps_everything_else(string template, string expected)
    {
        Assert.Equal(expected, TemplateRenderer.Render(template, Values, html: false));
    }

    [Fact]
    public void HTML_gets_each_value_encoded()
    {
        var rendered = TemplateRenderer.Render("<p>Hi {{name}}</p><a href=\"{{link}}\">Reset</a>", Values, html: true);

        Assert.Equal("<p>Hi Ada &lt;b&gt;&amp;amp;&lt;/b&gt; &quot;Lovelace&quot;</p><a href=\"https://example.test/reset?a=1&amp;b=2\">Reset</a>", rendered);
    }

    [Fact]
    public void Names_are_listed_once_in_order_of_first_use_across_texts_and_are_case_sensitive()
    {
        Assert.Equal(["b", "a", "A", "c"], TemplateRenderer.Names("{{b}} {{ a }} {{b}}", null, "{{A}}{{c}}{{a}}"));
    }

    [Theory]
    [InlineData("{{name}")]
    [InlineData("{name}}")]
    [InlineData("{{ }}")]
    [InlineData("{{1st}}")]
    [InlineData("{{first-name}}")]
    [InlineData("{{a b}}")]
    [InlineData("{{{name}}}")]
    [InlineData("}}")]
    public void Braces_that_are_not_a_placeholder_are_unbalanced(string text)
    {
        Assert.False(TemplateRenderer.IsBalanced(text));
    }

    [Fact]
    public void A_name_longer_than_64_characters_is_not_a_placeholder()
    {
        Assert.True(TemplateRenderer.IsBalanced("{{" + new string('a', 64) + "}}"));
        Assert.False(TemplateRenderer.IsBalanced("{{" + new string('a', 65) + "}}"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain { text } and {{ok}}")]
    public void Text_without_stray_braces_is_balanced(string? text)
    {
        Assert.True(TemplateRenderer.IsBalanced(text));
    }

    [Fact]
    public void Missing_values_are_listed()
    {
        Assert.Equal(["b", "c"], TemplateRenderer.Missing(["a", "b", "c"], new Dictionary<string, string> { ["a"] = "", ["z"] = "" }));
    }
}
