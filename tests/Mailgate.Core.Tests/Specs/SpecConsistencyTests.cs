using System.Text.RegularExpressions;

namespace Mailgate.Core.Tests.Specs;

/// <summary>
/// Keeps docs/specs honest: every feature has a spec, every requirement has a stable ID and names the tests
/// that verify it, and the index lists every spec.
/// </summary>
public partial class SpecConsistencyTests
{
    private static readonly string[] NotSpecs = ["README.md", "SPEC-TEMPLATE.md"];

    private static readonly string[] RequiredSections =
        ["## Purpose", "## Requirements", "## Verification", "## Known limitations", "## Change log"];

    private static readonly string Root = FindRepositoryRoot();
    private static readonly string SpecsDir = Path.Combine(Root, "docs", "specs");

    public static TheoryData<string> SpecFiles()
    {
        var data = new TheoryData<string>();
        foreach (var name in SpecFileNames())
        {
            data.Add(name);
        }

        return data;
    }

    private static IEnumerable<string> SpecFileNames() =>
        Directory.GetFiles(SpecsDir, "*.md").Select(f => Path.GetFileName(f)).Where(n => !NotSpecs.Contains(n));

    [Fact]
    public void There_is_at_least_one_spec_and_a_template()
    {
        Assert.NotEmpty(SpecFileNames());
        Assert.True(File.Exists(Path.Combine(SpecsDir, "SPEC-TEMPLATE.md")));
        Assert.True(File.Exists(Path.Combine(SpecsDir, "README.md")));
    }

    [Theory]
    [MemberData(nameof(SpecFiles))]
    public void Spec_has_the_required_header_and_sections(string file)
    {
        var text = File.ReadAllText(Path.Combine(SpecsDir, file));

        Assert.Matches(@"(?m)^Status: (Draft|Implemented|Deprecated)\s*$", text);
        Assert.Matches(@"(?m)^ID prefix: [A-Z]{3}\s*$", text);
        foreach (var section in RequiredSections)
        {
            Assert.Contains(section, text);
        }
    }

    [Theory]
    [MemberData(nameof(SpecFiles))]
    public void Every_requirement_names_its_tests_and_uses_the_specs_prefix(string file)
    {
        var text = File.ReadAllText(Path.Combine(SpecsDir, file));
        var prefix = PrefixRegex().Match(text).Groups[1].Value;
        var requirements = RequirementRegex().Matches(text).ToList();

        Assert.NotEmpty(requirements);
        foreach (var requirement in requirements)
        {
            var line = requirement.Value;
            Assert.StartsWith($"- **{prefix}-", line);
            Assert.Matches(@"— tests: (manual|[A-Za-z0-9_]+(, [A-Za-z0-9_]+)*)\s*$", line);
        }
    }

    [Fact]
    public void Requirement_ids_are_unique_across_all_specs()
    {
        var ids = SpecTexts().SelectMany(t => RequirementRegex().Matches(t)).Select(m => IdRegex().Match(m.Value).Value).ToList();

        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Every_cited_test_class_exists()
    {
        var testSources = Directory.GetFiles(Path.Combine(Root, "tests"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText)
            .ToList();

        var cited = SpecTexts().SelectMany(t => RequirementRegex().Matches(t))
            .Select(m => m.Value[(m.Value.LastIndexOf("— tests: ", StringComparison.Ordinal) + "— tests: ".Length)..])
            .SelectMany(list => list.Split(',', StringSplitOptions.TrimEntries))
            .Where(name => name != "manual")
            .Distinct();

        foreach (var name in cited)
        {
            var declared = new Regex($@"\bclass {Regex.Escape(name)}\b");
            Assert.True(testSources.Any(source => declared.IsMatch(source)), $"Spec cites test class '{name}' but it does not exist.");
        }
    }

    [Fact]
    public void The_index_lists_every_spec()
    {
        var readme = File.ReadAllText(Path.Combine(SpecsDir, "README.md"));

        foreach (var file in SpecFileNames())
        {
            Assert.Contains($"]({file})", readme);
        }
    }

    private static IEnumerable<string> SpecTexts() =>
        Directory.GetFiles(SpecsDir, "*.md")
            .Where(f => !NotSpecs.Contains(Path.GetFileName(f)))
            .Select(File.ReadAllText);

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mailgate.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Mailgate.slnx not found above the test output.");
    }

    [GeneratedRegex(@"(?m)^ID prefix: ([A-Z]{3})\s*$")]
    private static partial Regex PrefixRegex();

    [GeneratedRegex(@"(?m)^- \*\*[A-Z]{3}-\d{3}\*\*.*$")]
    private static partial Regex RequirementRegex();

    [GeneratedRegex(@"[A-Z]{3}-\d{3}")]
    private static partial Regex IdRegex();
}
