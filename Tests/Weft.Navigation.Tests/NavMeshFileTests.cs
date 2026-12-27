using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Packs;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>The <c>.wnav</c> file: its row in the table of formats, its bytes, what is refused, and what loads it (a folder, a cooked pack).</summary>
[Collection("Log")] // the log is the process's: a line another class writes on purpose must not count in this one
public sealed class NavMeshFileTests : NavigationFixture
{
    private sealed class Sink : ILogSink
    {
        public List<LogEntry> Entries { get; } = [];

        public void Write(in LogEntry entry)
        {
            lock (Entries)
            {
                Entries.Add(entry);
            }
        }

        public bool Has(LogLevel level, string text)
        {
            lock (Entries)
            {
                return Entries.Any(e => e.Level == level && e.Message.Contains(text, StringComparison.Ordinal));
            }
        }
    }

    private NavMeshData Baked(out Entity volume)
    {
        AddFloor();
        AddPillar(0, 0);
        volume = AddVolume();
        return BakeData(volume);
    }

    [Fact]
    public void TheFormatIsARowOfTheTableThatIsPackedAsItIsAndFoundByItsMagic()
    {
        AssetFormat format = AssetFormats.NavMesh;

        Assert.Equal((".wnav", AssetFormKind.Plain, "navmesh", 2), (format.Extension, format.Kind, format.AssetType, format.Version));
        Assert.Equal(NavMeshData.Magic, format.Magic);
        Assert.Equal(CookRule.None, format.Cook);
        Assert.Same(format, AssetFormats.Find("res://levels/one.wnav"));
        Assert.Same(format, AssetFormats.FindMagic("WNAV...."u8));
        Assert.Contains(".wnav", AssetFormats.ExtensionsOfType("navmesh"));
    }

    [Fact]
    public void AFileKeepsItsSettingsItsBoxAndItsMesh()
    {
        NavMeshData data = Baked(out _);

        byte[] bytes = data.ToBytes();
        NavMeshData back = NavMeshData.Parse(bytes);

        Assert.Equal("WNAV", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(data.Settings, back.Settings);
        Assert.Equal(data.Centre, back.Centre);
        Assert.Equal(new Double3(0, 3, 0), back.Centre);
        Assert.Equal(new System.Numerics.Vector3(24, 8, 24), back.Settings.Size);
        Assert.Equal(data.Mesh.ToArray(), back.Mesh.ToArray());
        Assert.Equal((byte)'N', back.Mesh[0]); // Recast's tiles in their own container: NVMS
        Assert.Equal(bytes, back.ToBytes());
    }

    [Fact]
    public void AFileThatIsNotAMeshOfThisVersionIsRefusedWithAReason()
    {
        byte[] good = Baked(out _).ToBytes();

        byte[] badMagic = [.. good];
        badMagic[0] = (byte)'X';
        Assert.Contains("does not start with WNAV", Assert.Throws<ContentException>(() => NavMeshData.Parse(badMagic, "res://a.wnav")).Message);
        Assert.Contains("res://a.wnav", Assert.Throws<ContentException>(() => NavMeshData.Parse(badMagic, "res://a.wnav")).Message);

        byte[] newer = [.. good];
        newer[4] = 3;
        Assert.Contains("version 3", Assert.Throws<ContentException>(() => NavMeshData.Parse(newer)).Message);
        Assert.Contains("newer engine", Assert.Throws<ContentException>(() => NavMeshData.Parse(newer)).Message);

        Assert.Contains("cut short", Assert.Throws<ContentException>(() => NavMeshData.Parse(good.AsSpan(0, 40))).Message);
        Assert.Contains("damaged", Assert.Throws<ContentException>(() => NavMeshData.Parse(good.AsSpan(0, good.Length - 5))).Message);
        Assert.Throws<ContentException>(() => NavMeshData.Parse([]));

        byte[] nan = [.. good];
        BitConverter.GetBytes(float.NaN).CopyTo(nan, 8);
        Assert.Contains("not valid numbers", Assert.Throws<ContentException>(() => NavMeshData.Parse(nan)).Message);
    }

    [Fact]
    public void AFileThatDoesNotLoadIsLoggedAndGivesTheVolumeNoMesh()
    {
        AddFloor();
        File.WriteAllBytes(Path.Combine(Root, "broken.wnav"), "WNAVnot really a mesh"u8.ToArray());
        var sink = new Sink();
        Log.AddSink(sink);
        try
        {
            Entity volume = AddVolume();
            uint id = Navigation.Load("res://broken.wnav");
            Ecs.Set(volume, Volume() with { NavMesh = id });

            Frame();

            Assert.False(Navigation.IsReady(volume));
            Assert.True(sink.Has(LogLevel.Error, "broken.wnav does not load"));
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public void ALoadOfAFileThatIsNotThereFailsAtOnceAndOneThatIsGetsTheSameIdEachTime()
    {
        Assert.Throws<FileNotFoundException>(() => Navigation.Load("res://nothing.wnav"));
        File.WriteAllBytes(Path.Combine(Root, "a.wnav"), Baked(out _).ToBytes());

        uint id = Navigation.Load("res://a.wnav");

        Assert.NotEqual(0u, id);
        Assert.Equal(id, Navigation.Load("res://a.wnav"));
        Assert.Equal(id, Navigation.Load("res://./a.wnav"));
        Assert.Equal("res://a.wnav", Navigation.PathOf(id));
        Assert.Equal(id, Navigation.IdOf("res://a.wnav"));
        Assert.Null(Navigation.PathOf(id + 100));
    }

    [Fact]
    public void AMeshThatWasBakedWithOtherSettingsThanTheVolumeHasNowIsWarnedAbout()
    {
        Entity volume;
        NavMeshData data = Baked(out volume);
        File.WriteAllBytes(Path.Combine(Root, "level.wnav"), data.ToBytes());
        uint id = Navigation.Load("res://level.wnav");
        var sink = new Sink();
        Log.AddSink(sink);
        try
        {
            // The same settings: loads and says nothing.
            Ecs.Set(volume, Volume() with { NavMesh = id });
            Frame();
            Assert.True(Navigation.IsReady(volume));
            Assert.False(sink.Has(LogLevel.Warning, "bake it again"));

            // A radius that is different: the mesh is still used, with a warning that names what changed.
            Ecs.Set(volume, Volume() with { NavMesh = id, AgentRadius = 0.8f });
            Frame();
            Assert.True(Navigation.IsReady(volume));
            Assert.True(sink.Has(LogLevel.Warning, "radius 0.4"));
            Assert.True(sink.Has(LogLevel.Warning, "bake it again"));
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public void ACookedPackLoadsTheFileAsItIs()
    {
        NavMeshData data = Baked(out _);
        string game = Path.Combine(Root, "game");
        Directory.CreateDirectory(Path.Combine(game, "levels"));
        File.WriteAllBytes(Path.Combine(game, "levels", "one.wnav"), data.ToBytes());
        string pack = Path.Combine(Root, "out", "game.wpak");
        Directory.CreateDirectory(Path.GetDirectoryName(pack)!);

        PackReport report = GamePacker.Pack(new PackRequest { Folder = game, Output = pack, Cooked = true, AllowNothingImported = true });

        using PackSource source = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", source);
        Assert.Equal(data.ToBytes(), files.ReadAllBytes("res://levels/one.wnav"));

        using var navigation = new NavigationSystem(Ecs, Physics, files);
        Entity volume = AddVolume();
        Ecs.Set(volume, Volume() with { NavMesh = navigation.Load("res://levels/one.wnav") });
        Frame();
        navigation.Update(0);
        Assert.True(navigation.IsReady(volume));
        Assert.True(navigation.TryFindPath(new Double3(-8, 0, 0), new Double3(8, 0, 0), [], out _));
    }
}
