using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Weft.Build.Tests;

public sealed class SolutionTests
{
    [Fact]
    public void EveryTestProjectIsInTheSolution()
    {
        // The solution is the list of what `./build.sh test` and CI run: a project that is not in it is never run.
        string root = Root();
        string solution = File.ReadAllText(Path.Combine(root, "Weft.slnx"));
        string[] projects = Directory.GetFiles(Path.Combine(root, "Tests"), "*.csproj", SearchOption.AllDirectories);

        Assert.NotEmpty(projects);
        Assert.All(projects, p => Assert.Contains($"\"{Path.GetRelativePath(root, p).Replace('\\', '/')}\"", solution, StringComparison.Ordinal));
    }
    [Fact]
    public void BothWrappersHaveTheSameCommands()
    {
        // Each handles a few commands and passes the others to Tools/Weft.Build: one that only build.sh handles is an unknown command on Windows.
        string root = Root();
        string[] shell = [.. Regex.Matches(File.ReadAllText(Path.Combine(root, "build.sh")), @"^  ([a-z-]+)\)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal)];
        string[] windows = [.. Regex.Matches(File.ReadAllText(Path.Combine(root, "build.ps1")), @"^    '([a-z-]+)'", RegexOptions.Multiline).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal)];

        Assert.Contains("export", shell);
        Assert.Equal(shell, windows);
    }

    [Fact]
    public void AChangeToAPageThatATestReadsRunsTheTests()
    {
        // CI does not build when only documentation changed: a page that a test compares with the code is not only documentation.
        string root = Root();
        string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "static_checks.yml"));
        string[] pages = [.. Directory.EnumerateFiles(Path.Combine(root, "Tests"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), "\"Docs\"((?:, \"[^\"]+\")+)").Select(m => "Docs/" + m.Groups[1].Value[2..].Replace("\"", "", StringComparison.Ordinal).Replace(", ", "/", StringComparison.Ordinal)))
            .Distinct()
            .Where(page => File.Exists(Path.Combine(root, page)))];

        Assert.Contains("Docs/manual/editor/index.md", pages);
        Assert.All(pages, page => Assert.Contains(page, workflow, StringComparison.Ordinal));
        Assert.DoesNotContain(":!mkdocs.yml", workflow, StringComparison.Ordinal);                        // VersionCheckTests reads it
    }

    /// <summary>The root of the repository.</summary>
    internal static string Root()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Weft.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Weft.slnx not found above the test output.");
        }

        return root;
    }
}
