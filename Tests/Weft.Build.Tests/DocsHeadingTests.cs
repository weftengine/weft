using System;
using System.IO;
using Xunit;

namespace Weft.Build.Tests;

/// <summary>
/// <c>./build.sh docs</c> checks the pages before it builds the site: Python-Markdown drops the trailing <c>#</c> of an ATX heading, so <c>## From C#</c> would be published as "From C".
/// The checks run in <c>dotnet test</c> too, so that CI catches a heading like that without the (slow) site build.
/// </summary>
public sealed class DocsHeadingTests
{
    [Theory]
    [InlineData("## From C#")]
    [InlineData("# Using it from C#  ")]
    [InlineData("### Notes on C#\r")]
    [InlineData("##C#")]
    [InlineData("#### Closing sequence ##")]
    public void AHeadingThatEndsInAHashIsFound(string heading)
    {
        Assert.Equal([2], DocsCommand.HeadingsEndingInHash("text\n" + heading + "\nmore"));
    }

    [Theory]
    [InlineData("## From C\\#")]
    [InlineData("## C# and Luau")]
    [InlineData("## From C sharp")]
    [InlineData("##")]
    [InlineData("## #")]
    [InlineData("A line that ends in C#")]
    [InlineData("    ## An indented code line ending in C#")]
    [InlineData("####### Seven hashes are not a heading C#")]
    public void AnythingElseIsLeftAlone(string line)
    {
        Assert.Empty(DocsCommand.HeadingsEndingInHash(line));
    }

    [Fact]
    public void HeadingsInsideCodeFencesAreIgnored()
    {
        const string Page = "# Page\n\n```sh\n# a comment in C#\n```\n\n~~~\n## Not a heading C#\n~~~\n\n## From C#\n";

        Assert.Equal([11], DocsCommand.HeadingsEndingInHash(Page));
    }

    [Fact]
    public void NoPageOfTheDocsHasAHeadingThatEndsInAHash()
    {
        Assert.Empty(DocsCommand.CheckHeadings(RepositoryRoot()));
    }

    [Fact]
    public void AMissingDocsFolderHasNothingToCheck()
    {
        DirectoryInfo empty = Directory.CreateTempSubdirectory("weft-docs-");
        try
        {
            Assert.Empty(DocsCommand.CheckHeadings(empty.FullName));
        }
        finally
        {
            empty.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheGeneratedApiPagesAreNotChecked()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("weft-docs-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "Docs", "api", "csharp"));
            Directory.CreateDirectory(Path.Combine(root.FullName, "Docs", "manual"));
            File.WriteAllText(Path.Combine(root.FullName, "Docs", "api", "csharp", "Weft.X.md"), "# A type in C#\n");
            File.WriteAllText(Path.Combine(root.FullName, "Docs", "manual", "page.md"), "# Page\n\n## From C#\n");

            string problem = Assert.Single(DocsCommand.CheckHeadings(root.FullName));
            Assert.StartsWith("Docs/manual/page.md:3:", problem, StringComparison.Ordinal);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheCheckCommandSucceedsOnTheDocsAndFailsOnABadHeading()
    {
        Assert.Equal(0, DocsCommand.Run(RepositoryRoot(), ["check"]));

        DirectoryInfo root = Directory.CreateTempSubdirectory("weft-docs-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "Docs"));
            File.WriteAllText(Path.Combine(root.FullName, "Docs", "page.md"), "## From C#\n");

            Assert.Equal(1, DocsCommand.Run(root.FullName, ["check"]));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static string RepositoryRoot()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException("Weft.slnx not found above the test output.");
    }
}
