using System;
using System.IO;
using Xunit;

namespace Weft.Build.Tests;

public sealed class SolutionTests
{
    [Fact]
    public void EveryTestProjectIsInTheSolution()
    {
        // The solution is the list of what `./build.sh test` and CI run: a project that is not in it is never run.
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Weft.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Weft.slnx not found above the test output.");
        }

        string solution = File.ReadAllText(Path.Combine(root, "Weft.slnx"));
        string[] projects = Directory.GetFiles(Path.Combine(root, "Tests"), "*.csproj", SearchOption.AllDirectories);

        Assert.NotEmpty(projects);
        Assert.All(projects, p => Assert.Contains($"\"{Path.GetRelativePath(root, p).Replace('\\', '/')}\"", solution, StringComparison.Ordinal));
    }
}
