using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>A file that holds clips and nothing to draw, which is what an animation is exported to on its own (Mixamo without skin, a Blender armature).</summary>
public sealed class AnimationOnlyFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("weft-anim-only").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static byte[] Walk() => new RigGltf(new("mixamorig:Hips", -1, new Vector3(0, 100, 0)), new("mixamorig:Spine", 0, new Vector3(0, 10, 0))) { Armature = 0.01f }
        .Clip("Armature|mixamo.com|Layer0", 1f, new RigGltf.Channel("mixamorig:Hips", new Vector3(0, 100, 0), new Vector3(0, 100, 200)), new RigGltf.Channel("mixamorig:Spine", Turn: Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.5f)))
        .ToBytes();

    private static void HasTheWalk(ModelData model)
    {
        Assert.Empty(model.Meshes);
        Assert.Empty(model.Instances);
        Assert.Equal((Vector3.Zero, Vector3.Zero), (model.BoundsMin, model.BoundsMax));
        AnimationClipData clip = Assert.Single(model.Animations);
        Assert.Equal(("Armature|mixamo.com|Layer0", 1f), (clip.Name, clip.Duration));
        Assert.Equal(["mixamorig:Hips", "mixamorig:Spine"], clip.Channels.Select(c => c.TargetName));
        Assert.Equal([0f, 100f, 0f, 0f, 100f, 200f], clip.Channels[0].Values);
    }

    [Fact]
    public void ItsClipsAreReadWithTheNamesOfTheJointsTheyMove() => HasTheWalk(GltfLoader.Load(Walk(), "", new ContentOptions(), "walk"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItImportsAndLoadsFromTheArtifactAndFromTheSource(bool import)
    {
        File.WriteAllBytes(Path.Combine(_root, "walk.gltf"), Walk());
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        if (import)
        {
            ImportReport report = new AssetImporter(files).Run();
            Assert.Empty(report.Failed);
            Assert.Equal(["walk.gltf"], report.Imported);
        }

        HasTheWalk(new ContentLoader(files).LoadModel("res://walk.gltf"));
    }
}
