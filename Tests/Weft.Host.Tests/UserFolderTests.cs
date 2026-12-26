using System;
using System.IO;
using Weft.Content.Packages;
using Weft.Host;
using Xunit;

namespace Weft.Host.Tests;

// The environment is process-wide; the tests of this assembly run one after the other (AssemblyInfo.cs).
public sealed class UserFolderTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("weft-userfolder-");

    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void ThePlayersFolderIsNeverRelativeWhenTheDataFolderDoesNotExistYet()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "XDG_DATA_HOME names the local application data folder on Linux.");
        string game = Path.Combine(_dir.FullName, "game");
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, GameManifest.FileName), "<Game name=\"Big Truck\" organization=\"Acme\" version=\"1.0.0\"/>");
        GameManifest? manifest = GameManifest.Load(game, out var problems);
        Assert.Empty(problems);

        string missing = Path.Combine(_dir.FullName, "no-such-folder");
        string? before = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", missing);
        try
        {
            Assert.Equal(Path.Combine(missing, "Weft", "Truck"), ScriptSession.UserDirectoryFor("games/Truck", null, manifest: null));
            Assert.Equal(Path.Combine(missing, "Acme", "Big Truck"), ScriptSession.UserDirectoryFor(game, null, manifest));
            Assert.False(Directory.Exists(missing)); // asking makes nothing: what writes there does
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", before);
        }
    }

    [Fact]
    public void AModThatThePlayerUnpackedReachesNothingThroughALink()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a symbolic link needs a privilege on Windows.");
        string mod = Path.Combine(_dir.FullName, "user", "mods", "evil");
        Directory.CreateDirectory(mod);
        Directory.CreateDirectory(Path.Combine(_dir.FullName, "game"));
        File.WriteAllText(Path.Combine(_dir.FullName, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(mod, "mod.wmod"), "<Mod id=\"evil\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        File.WriteAllText(Path.Combine(mod, "main.luau"), "local text = fs.read_text('mod://evil/out/secret.txt') assert(text == nil, text)");
        File.CreateSymbolicLink(Path.Combine(mod, "out"), _dir.FullName);

        using ScriptSession session = ScriptSession.StartGame(Path.Combine(_dir.FullName, "game"), Path.Combine(_dir.FullName, "user"));

        Assert.False(session.Files!.Exists("user://mods/evil/out/secret.txt"));
        Assert.True(session.Files.Exists("mod://evil/main.luau"));
    }
}
