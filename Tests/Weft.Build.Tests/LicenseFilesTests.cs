using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Weft.Build.Tests;

public sealed class LicenseFilesTests
{
    [Fact]
    public void EveryLicenseInThirdPartyIsInTheList()
    {
        string thirdParty = Path.Combine(SolutionTests.Root(), "ThirdParty");
        string[] listed = [.. LicenseFiles.All.Where(l => l.From.StartsWith("ThirdParty/", StringComparison.Ordinal)).SelectMany(l => l.Files.Select(f => $"{l.Name}/{f}"))];

        // What a library calls its license, wherever it keeps it. Steamworks has none to pass on (Legal/THIRD_PARTY_NOTICES.md).
        string[] found = [.. new DirectoryInfo(thirdParty).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => (f.Name.Contains("license", StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith("COPYING", StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith("NOTICE", StringComparison.OrdinalIgnoreCase))
                && f.Extension is not (".h" or ".c" or ".cpp"))
            .Select(f => Path.GetRelativePath(thirdParty, f.FullName).Replace('\\', '/'))
            .Where(f => !f.StartsWith("steamworks/", StringComparison.Ordinal))];
        Assert.NotEmpty(found);
        Assert.All(found, f => Assert.Contains(listed, l => f == l || f.StartsWith(l + "/", StringComparison.Ordinal)));
        Assert.All(Directory.GetDirectories(thirdParty).Select(d => Path.GetFileName(d)!).Except(["steamworks"]), d => Assert.Contains(LicenseFiles.All, l => l.Name == d));
    }

    [Fact]
    public void TheyAreWrittenWithThoseOfDotnetAndTheEngine()
    {
        string folder = Directory.CreateTempSubdirectory("weft-licenses-").FullName;
        try
        {
            string package = Path.Combine(folder, "package");
            Directory.CreateDirectory(package);
            File.WriteAllText(Path.Combine(package, "LICENSE.TXT"), "the license of .NET");
            File.WriteAllText(Path.Combine(package, "THIRD-PARTY-NOTICES.TXT"), "its notices");
            string licenses = Path.Combine(folder, "licenses");
            Directory.CreateDirectory(licenses);
            File.WriteAllText(Path.Combine(licenses, "old.txt"), "of an earlier publish");

            LicenseFiles.Write(SolutionTests.Root(), licenses, package);

            foreach (string file in new[] { "THIRD_PARTY_NOTICES.md", "weft/LICENSE", "weft/NOTICE", "openal-soft/COPYING", "freetype/docs/FTL.TXT", "ktx/LICENSES/Apache-2.0.txt", "rmlui/Source/Debugger/LICENSE.txt", "lexbor/LICENSE", "lexbor/NOTICE", "inter/Inter-LICENSE.txt", "dotnet/LICENSE.TXT" })
            {
                Assert.True(new FileInfo(Path.Combine(licenses, file)) is { Exists: true, Length: > 0 }, file);
            }

            Assert.False(File.Exists(Path.Combine(licenses, "old.txt")));
            File.Delete(Path.Combine(package, "LICENSE.TXT"));
            Assert.ThrowsAny<IOException>(() => LicenseFiles.Write(SolutionTests.Root(), licenses, package));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
