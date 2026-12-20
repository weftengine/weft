using System;
using System.IO;
using Weft.Runtime;
using Xunit;

namespace Weft.Runtime.Tests;

/// <summary>The files that <c>--screenshot</c> and <c>--ktx2</c> write: the folder they go in is created.</summary>
public class OutputFileTests
{
    [Fact]
    public void WriteCreatesTheFoldersOfThePath()
    {
        string root = Path.Combine(Path.GetTempPath(), "weft-output-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(root, "shots", "deep", "frame.png");
            OutputFile.Write(path, [1, 2, 3]);

            Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WriteReplacesAnExistingFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "weft-output-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(root, "frame.png");
            OutputFile.Write(path, [1, 2, 3, 4]);
            OutputFile.Write(path, [9]);

            Assert.Equal([9], File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WriteTakesAPathWithoutAFolder()
    {
        string previous = Directory.GetCurrentDirectory();
        string root = Path.Combine(Path.GetTempPath(), "weft-output-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Directory.SetCurrentDirectory(root);
            OutputFile.Write("frame.png", [7]);

            Assert.Equal([7], File.ReadAllBytes(Path.Combine(root, "frame.png")));
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
            Directory.Delete(root, recursive: true);
        }
    }
}
