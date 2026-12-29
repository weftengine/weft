using System;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>References to a clip of a file: <c>res://anims/walk.glb#Walk</c>.</summary>
public sealed class AssetPartTests : IDisposable
{
    private const string LongName = "Armature|mixamo.com|Layer0";

    private readonly string _root = Directory.CreateTempSubdirectory("weft-part").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly AssetDatabase _assets;

    public AssetPartTests()
    {
        _files.Mount("res://", new DirectorySource(_root, writable: true));
        _assets = new AssetDatabase(_files);
        Write("anims/walk.gltf", System.Text.Encoding.UTF8.GetString(new RigGltf(new RigGltf.Joint("Hips", -1, default)).ToBytes()));
        Assert.True(new AssetImporter(_files).Run().Success);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string path, string text)
    {
        string full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Theory]
    [InlineData("res://walk.glb#Walk", "res://walk.glb", "Walk")]
    [InlineData("res://WALK.GLTF#Walk/fast", "res://WALK.GLTF", "Walk/fast")]
    [InlineData("res://walk.fbx#Walk", "res://walk.fbx", "Walk")]
    [InlineData("res://prop.obj#Idle", "res://prop.obj", "Idle")]
    [InlineData("res://old.dae#Walk", "res://old.dae", "Walk")]
    [InlineData("res://c#/walk.glb#Walk #2", "res://c#/walk.glb", "Walk #2")]
    [InlineData("res://walk.glb#run.glb#Run", "res://walk.glb", "run.glb#Run")]
    [InlineData("res://walk.glb#", "res://walk.glb", "")]
    [InlineData("res://walk.glb#" + LongName, "res://walk.glb", LongName)]
    [InlineData("res://walk.glb", "res://walk.glb", null)]
    [InlineData("res://notes#1.txt", "res://notes#1.txt", null)]
    [InlineData("", "", null)]
    public void AFileEndsAtTheFirstMarkAfterTheExtensionOfAModel(string path, string file, string? part)
    {
        Assert.Equal(part is not null, AssetPart.TrySplit(path, out string gotFile, out string gotPart));
        Assert.Equal((file, part ?? ""), (gotFile, gotPart));
        Assert.Equal(file, AssetPart.FileOf(path));
    }

    [Fact]
    public void AClipHasTheUidOfItsFileAndIsFoundWhereTheFileWent()
    {
        AssetUid uid = _assets.UidOf("res://anims/walk.gltf");
        Assert.False(uid.IsNone);
        AssetRef clip = _assets.RefOf("res://anims/./walk.gltf#" + LongName);
        Assert.Equal(new AssetRef("res://anims/walk.gltf#" + LongName, uid), clip);
        Assert.Equal(clip.Path, _assets.Resolve(clip));

        Directory.CreateDirectory(Path.Combine(_root, "moved"));
        File.Move(Path.Combine(_root, "anims/walk.gltf"), Path.Combine(_root, "moved/stroll.gltf"));
        File.Move(Path.Combine(_root, "anims/walk.gltf.wimp"), Path.Combine(_root, "moved/stroll.gltf.wimp"));
        _assets.Refresh();
        Assert.Equal("res://moved/stroll.gltf#" + LongName, _assets.Resolve(clip));
        Assert.Null(_assets.Resolve(AssetRef.FromPath(clip.Path)));
    }

    [Fact]
    public void RenamingAFileRewritesTheReferencesToItsClipsAndKeepsTheirNames()
    {
        AssetUid uid = _assets.UidOf("res://anims/walk.gltf");
        string Scene(string file) => $"""
            <Scene version="1" uid="{AssetUid.Parse("uid://4k2m9x7q1w3ze")}">
              <Animator Animation="{file}#{LongName}|{uid}"/>
              <Animator Animation='{file}#Run'/>
              <Animator Animation="{file}"/>
              <Animator Animation="res://anims/other.gltf#Walk"/>
            </Scene>
            """;
        Write("a.wscn", Scene("res://anims/walk.gltf"));
        Write("a.luau", $"animation:play(e, \"res://anims/walk.gltf#Run|{uid}\") -- once\nanimation:play(e, 'res://anims/walk.gltf#Walk')");

        RewriteReport report = AssetReferences.Rewrite(_assets, "res://anims/walk.gltf", "res://moves/stroll.gltf");

        Assert.Equal(3, report.Changes.Count);
        Assert.Equal(Scene("res://moves/stroll.gltf"), File.ReadAllText(Path.Combine(_root, "a.wscn")));
        Assert.Equal([1, 2], report.ScriptMentions.Select(m => m.Line)); // each place once: the UID after the clip's name belongs to the path before it
    }
}
