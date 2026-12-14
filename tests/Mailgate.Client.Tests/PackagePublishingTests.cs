namespace Mailgate.Client.Tests;

/// <summary>
/// The client packages are published to GitHub Packages by one workflow (client.md CLN-015, CLN-016). These checks read
/// the workflow file as text: what starts it, what it may do and which token it uses.
/// </summary>
public class PackagePublishingTests
{
    private static readonly string Root = FindRepositoryRoot();
    private static readonly string WorkflowPath = Path.Combine(Root, ".github", "workflows", "publish-client.yml");

    private static string Workflow() => File.ReadAllText(WorkflowPath);

    [Fact]
    public void The_workflow_runs_only_for_client_version_tags()
    {
        var text = Workflow();

        Assert.Contains("tags:", text);
        Assert.Contains("'client-v*'", text);
        Assert.DoesNotContain("branches:", text);
        Assert.DoesNotContain("pull_request", text);
        Assert.DoesNotContain("workflow_dispatch", text);
    }

    [Fact]
    public void The_workflow_may_only_read_the_code_and_write_packages()
    {
        var text = Workflow();

        Assert.Contains("contents: read", text);
        Assert.Contains("packages: write", text);
        Assert.DoesNotContain("write-all", text);
        Assert.DoesNotContain("contents: write", text);
    }

    [Fact]
    public void The_workflow_uses_only_its_own_token_and_the_owners_feed()
    {
        var text = Workflow();
        var secrets = System.Text.RegularExpressions.Regex.Matches(text, @"secrets\.([A-Za-z0-9_]+)")
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .ToList();

        Assert.Equal(["GITHUB_TOKEN"], secrets);
        Assert.Contains("https://nuget.pkg.github.com/${{ github.repository_owner }}/index.json", text);
    }

    [Fact]
    public void The_workflow_tests_then_packs_both_packages_at_the_tag_version()
    {
        var text = Workflow();

        var test = text.IndexOf("dotnet test tests/Mailgate.Client.Tests", StringComparison.Ordinal);
        var pack = text.IndexOf("dotnet pack src/Mailgate.Client ", StringComparison.Ordinal);
        Assert.True(test >= 0, "the client tests must run");
        Assert.True(pack > test, "packing must come after the tests");
        Assert.Contains("dotnet pack src/Mailgate.Client.Identity ", text);
        Assert.Contains("-p:Version=\"$VERSION\"", text);
        Assert.Contains("${GITHUB_REF_NAME#client-v}", text);
    }

    [Fact]
    public void Both_packages_point_at_this_repository()
    {
        foreach (var project in new[] { "Mailgate.Client", "Mailgate.Client.Identity" })
        {
            var csproj = File.ReadAllText(Path.Combine(Root, "src", project, project + ".csproj"));
            Assert.Contains("<RepositoryUrl>https://github.com/CSharpForge/mailgate</RepositoryUrl>", csproj);
            Assert.Contains("<IsPackable>true</IsPackable>", csproj);
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mailgate.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Mailgate.slnx not found above the test output.");
    }
}
