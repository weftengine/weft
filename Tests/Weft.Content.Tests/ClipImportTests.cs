using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>What the import settings of a model say of its clips: what each moves of a character with root motion.</summary>
public sealed class ClipImportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("weft-clip-import").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AnImportedClipMovesWhatItsSettingsSay()
    {
        var hips = new RigGltf.Joint("Hips", -1, Vector3.UnitY);
        File.WriteAllBytes(Path.Combine(_root, "hero.gltf"), new RigGltf(hips)
            .Clip("Jump", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 2f))
            .Clip("Idle & sway", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitX))
            .Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitZ))
            .ToBytes());
        File.WriteAllText(Path.Combine(_root, "hero.gltf.wimp"), "<Import><Clip name=\"Jump\" height=\"false\"/><Clip name=\"Idle &amp; sway\" travel=\"false\" height=\"0\" turn=\"false\"/><Clip name=\"Gone\" turn=\"false\"/></Import>");
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        Assert.Empty(new AssetImporter(files).Run().Failed);

        AnimationClipData[] clips = [.. new ContentLoader(files).LoadAnimations("res://hero.gltf").Clips];
        Assert.Equal([RootMotionParts.Travel | RootMotionParts.Turn, RootMotionParts.None, RootMotionParts.All], clips.Select(static c => c.RootMotion));
        var other = new SkinData("Other", [new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One), new SkeletonJoint("Hips", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)]);
        Assert.Equal(RootMotionParts.None, clips[1].BindTo(other).RootMotion);
    }

    [Fact]
    public void TheClipIsEditedInTheTextAndTheRestOfItStays()
    {
        const string Sidecar = "<Import version=\"2\">\n  <!-- keep -->\n  <Clip name='Walk' loop='true' turn='false'/>\n</Import>\n";
        string both = ImportSidecar.SetClipRootMotion(Sidecar, "A \"b\" & <c>", RootMotionParts.Travel);
        Assert.Equal("<Import version=\"2\">\n  <!-- keep -->\n  <Clip name='Walk' loop='true' turn='false'/>\n  <Clip name=\"A &quot;b&quot; &amp; &lt;c&gt;\" height=\"false\" turn=\"false\"/>\n</Import>\n", both);
        Assert.Equal(Sidecar, ImportSidecar.SetClipRootMotion(both, "A \"b\" & <c>", RootMotionParts.All));

        string walk = ImportSidecar.SetClipRootMotion(Sidecar, "Walk", RootMotionParts.None);
        Assert.Contains("<Clip name=\"Walk\" loop=\"true\" travel=\"false\" height=\"false\" turn=\"false\"/>", walk, StringComparison.Ordinal);
        Assert.Contains("<Clip name=\"Walk\" loop=\"true\"/>", ImportSidecar.SetClipRootMotion(walk, "Walk", RootMotionParts.All), StringComparison.Ordinal);

        Assert.Equal("<Import>\n  <Clip name=\"Jump\" height=\"false\"/>\n</Import>\n", ImportSidecar.SetClipRootMotion("", "Jump", RootMotionParts.Travel | RootMotionParts.Turn));
        Assert.Equal("", ImportSidecar.SetClipRootMotion("", "Jump", RootMotionParts.All));
        Assert.Throws<ContentException>(() => ImportSidecar.SetClipRootMotion("<Other/>", "Jump", RootMotionParts.None));
        Assert.Throws<ContentException>(() => ImportSidecar.SetClipRootMotion("", " Jump", RootMotionParts.None)); // a name that the settings do not take
    }
}
