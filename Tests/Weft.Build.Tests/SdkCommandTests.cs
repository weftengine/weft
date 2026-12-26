using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Weft.Build.Tests;

/// <summary><c>./build.sh sdk steam</c>, on archives made here: the real SDK may not be in the repository.</summary>
public sealed class SdkCommandTests : IDisposable
{
    private static readonly string[] s_libraries = ["linux64/libsteam_api.so", "win64/steam_api64.dll", "osx/libsteam_api.dylib"];

    private readonly string _root = Directory.CreateTempSubdirectory("weft-sdk-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheLibrariesAndTheHeadersAreUnpacked()
    {
        Assert.Equal(0, SdkCommand.Run(_root, ["steam", Archive([.. s_libraries], header: true)]));

        Assert.Equal("new win64/steam_api64.dll", File.ReadAllText(InSteamworks("lib/win-x64/steam_api64.dll")));
        Assert.Equal("new steam_api.h", File.ReadAllText(InSteamworks("include/steam/steam_api.h")));
        string[] sums = File.ReadAllLines(InSteamworks("lib/SHA256SUMS"));
        Assert.Equal(3, sums.Length);
        Assert.Contains($"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("new linux64/libsteam_api.so")))}  lib/linux-x64/libsteam_api.so", sums);
    }

    [Theory]
    [InlineData(2, true)] // a library is missing
    [InlineData(3, false)] // the headers are
    public void AnArchiveThatIsNotTheSdkChangesNothing(int libraries, bool header)
    {
        string library = InSteamworks("lib/linux-x64/libsteam_api.so");
        Directory.CreateDirectory(Path.GetDirectoryName(library)!);
        File.WriteAllText(library, "committed");

        Assert.Equal(1, SdkCommand.Run(_root, ["steam", Archive(s_libraries[..libraries], header)]));

        Assert.Equal("committed", File.ReadAllText(library));
        Assert.Equal([library], Directory.GetFiles(InSteamworks(""), "*", SearchOption.AllDirectories));
    }

    private string InSteamworks(string path) => Path.GetFullPath(Path.Combine(_root, "ThirdParty", "steamworks", path));

    private string Archive(string[] libraries, bool header)
    {
        string path = Path.Combine(_root, "sdk.zip");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string library in libraries)
        {
            Add(zip, "sdk/redistributable_bin/" + library, "new " + library);
        }

        if (header)
        {
            Add(zip, "sdk/public/steam/steam_api.h", "new steam_api.h");
        }

        return path;
    }

    private static void Add(ZipArchive zip, string name, string contents)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(contents);
    }
}
