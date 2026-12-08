using System;
using System.IO;
using Weft.Editor.Settings;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Tests that change the environment of the process, so nothing runs beside them.</summary>
[CollectionDefinition("environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentGroup;

[Collection("environment")]
public sealed class UserFolderTests
{
    [Fact]
    public void TheEditorsFoldersAreNeverRelativeWhenTheDataFolderDoesNotExistYet()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "XDG_DATA_HOME names the local application data folder on Linux.");
        using var folder = new ManifestFolder();
        folder.Write("game.wgam", "<Game name=\"Big Truck\" organization=\"Acme\" version=\"1.0.0\"/>\n");
        string missing = Path.Combine(folder.Root, "no-such-folder");
        string? before = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", missing);
        try
        {
            Assert.Equal(Path.Combine(missing, "Weft", "Editor"), EditorApp.EditorFolder);
            Assert.Equal(Path.Combine(missing, "Acme", "Big Truck"), GameSettingsForm.Open(folder.Root).PlayerFolder);
            Assert.False(Directory.Exists(missing));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", before);
        }
    }
}
