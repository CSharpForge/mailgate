using System.Net;
using System.Text.RegularExpressions;

namespace Mailgate.Core.Templates;

/// <summary>
/// Plain <c>{{name}}</c> placeholders (templates.md TPL-002, TPL-003): a value goes in as given in the subject and text body, HTML-encoded in
/// the HTML body. There is nothing else: no conditions, loops or escapes.
/// </summary>
public static partial class TemplateRenderer
{
    public const int MaxNameLength = 64;

    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_]{0,63})\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    /// <summary>True when <paramref name="name"/> can be a placeholder's name.</summary>
    public static bool IsName(string? name) => name is not null && Name().IsMatch(name);

    /// <summary>False when the text holds <c>{{</c> or <c>}}</c> that is not part of a placeholder.</summary>
    public static bool IsBalanced(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        var rest = Placeholder().Replace(text, "\0");
        return !rest.Contains("{{", StringComparison.Ordinal) && !rest.Contains("}}", StringComparison.Ordinal)
            && !Adjacent(rest);
    }

    /// <summary>The placeholder names used in the texts, each once, in order of first use.</summary>
    public static IReadOnlyList<string> Names(params string?[] texts)
    {
        var names = new List<string>();
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            foreach (Match match in Placeholder().Matches(text))
            {
                var name = match.Groups[1].Value;
                if (!names.Contains(name, StringComparer.Ordinal))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    /// <summary>The names that have no value, in the order given.</summary>
    public static IReadOnlyList<string> Missing(IEnumerable<string> names, IReadOnlyDictionary<string, string> values) =>
        names.Where(n => !values.ContainsKey(n)).ToList();

    /// <summary>The text with every placeholder replaced by its value. Every name must have a value (see <see cref="Missing"/>).</summary>
    public static string Render(string text, IReadOnlyDictionary<string, string> values, bool html) =>
        Placeholder().Replace(text, match =>
        {
            var value = values[match.Groups[1].Value];
            return html ? WebUtility.HtmlEncode(value) : value;
        });

    /// <summary>A brace right next to a replaced placeholder (<c>{{{a}}}</c>) is a stray brace too.</summary>
    private static bool Adjacent(string rest) =>
        rest.Contains("{\0", StringComparison.Ordinal) || rest.Contains("\0}", StringComparison.Ordinal);
}
