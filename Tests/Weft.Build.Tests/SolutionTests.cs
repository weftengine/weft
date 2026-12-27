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
