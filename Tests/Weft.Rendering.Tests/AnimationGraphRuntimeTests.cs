using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Linq;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;
using Weft.Content.Assets;

namespace Weft.Rendering.Tests;

public class AnimationGraphRuntimeTests
{
    private static SkinData TwoJointSkin() => new("Rig", [
        new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
        new SkeletonJoint("Arm", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
    ]);

    private static IReadOnlyList<AnimationClipData> TestClips() =>
    [
        new("Idle", 1f, [new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 0f, 0f, 0f, 0f, 0f], 3)]),
        new("Walk", 1f, [new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 0f, 0f, 2f, 0f, 0f], 3)]),
        new("Run", 1f, [new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 0f, 0f, 10f, 0f, 0f], 3)]),
        new("WaveArm", 1f, [
            new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [99f, 0f, 0f, 99f, 0f, 0f], 3),
            new AnimationChannelData(1, "Arm", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 5f, 0f, 0f, 5f, 0f], 3),
        ]),
    ];

    [Fact]
    public void Blend1DInterpolatesByParameter()
    {
        SkinData skin = TwoJointSkin();
        IReadOnlyList<AnimationClipData> clips = TestClips();
        GraphNode c0 = TestGraphs.Node("c0", "clip.sample", ("clip", "Idle"));
        GraphNode c1 = TestGraphs.Node("c1", "clip.sample", ("clip", "Walk"));
        GraphNode c2 = TestGraphs.Node("c2", "clip.sample", ("clip", "Run"));
        GraphNode b = TestGraphs.Blend("b", "blend.1d", 3, ("param", "speed"), ("thresholds", "0,1,2"));
        GraphDocument doc = TestGraphs.Of([c0, c1, c2, b], [new GraphLink("c0", "out", "b", "p0"), new GraphLink("c1", "out", "b", "p1"), new GraphLink("c2", "out", "b", "p2"), new GraphLink("b", "out", "o", "in")], "speed");

        CompiledAnimationGraph graph = AnimationGraphCompiler.Compile(doc).Graph!;
        var inst = new AnimationGraphInstance(graph);
        AnimationPose pose = AnimationPose.FromRestPose(skin);

        inst.SetParam("speed", 1.5f); // halfway between Walk (at t=0.5 -> 1.0) and Run (at t=0.5 -> 5.0) => 3.0
        inst.Evaluate(skin, clips, 0.5f, pose);
        Assert.Equal(3f, pose.Translations[0].X, 2);
    }

    [Theory]
    [InlineData(-3f, 0f)] // before the first, the first alone
    [InlineData(5f, 5f)]
    [InlineData(6.25f, 6.25f)]
    [InlineData(20f, 8f)]
    public void ABlendHasAsManyInputsAsItIsGiven(float speed, float expected)
    {
        const int Count = 9;
        AnimationClipData[] clips = [.. Enumerable.Range(0, Count).Select(static i => new AnimationClipData($"At{i}", 1f, [new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f], [i, 0f, 0f], 3)]))];
        GraphNode[] nodes = [.. clips.Select(static (clip, i) => TestGraphs.Node($"c{i}", "clip.sample", ("clip", clip.Name))), TestGraphs.Blend("b", "blend.1d", Count, ("param", "speed"), ("thresholds", "0,1,2,3,4,5,6,7,8"))];
        GraphLink[] links = [.. clips.Select(static (_, i) => new GraphLink($"c{i}", "out", "b", $"p{i}")), new GraphLink("b", "out", "o", "in")];
        var instance = new AnimationGraphInstance(AnimationGraphCompiler.Compile(TestGraphs.Of(nodes, links, "speed")).Graph!);
        AnimationPose pose = AnimationPose.FromRestPose(TwoJointSkin());

        instance.SetParam("speed", speed);
        instance.Evaluate(TwoJointSkin(), clips, 0.1f, pose);

        Assert.Equal(expected, pose.Translations[0].X, 4);
    }

    [Fact]
    public void LayerBlendRespectsJointMask()
    {
        SkinData skin = TwoJointSkin();
        IReadOnlyList<AnimationClipData> clips = TestClips();
        GraphNode baseClip = TestGraphs.Node("c0", "clip.sample", ("clip", "Idle"));
        GraphNode layerClip = TestGraphs.Node("c1", "clip.sample", ("clip", "WaveArm"));
        GraphNode layer = TestGraphs.Node("l", "blend.layer", ("weight", "1"), ("mask", "Arm"));
        GraphDocument doc = TestGraphs.Of([baseClip, layerClip, layer], [new GraphLink("c0", "out", "l", "base"), new GraphLink("c1", "out", "l", "layer"), new GraphLink("l", "out", "o", "in")], "speed");

        var inst = new AnimationGraphInstance(AnimationGraphCompiler.Compile(doc).Graph!);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        inst.Evaluate(skin, clips, 0.1f, pose);
        Assert.Equal(0f, pose.Translations[0].X, 3); // Root untouched
        Assert.Equal(5f, pose.Translations[1].Y, 3); // Arm blended
    }

    [Fact]
    public void StateMachineTransitionsEventsAndRootMotion()
    {
        SkinData skin = TwoJointSkin();
        IReadOnlyList<AnimationClipData> clips = TestClips();
        GraphNode sm = TestGraphs.Machine([TestGraphs.State("Idle", "Idle"), TestGraphs.State("Walk", "Walk", events: TestGraphs.At(0.3f, "Step"))], TestGraphs.Goes("Idle", "Walk", "speed", TransitionCompare.Greater, "0.5", 0.2f));
        GraphDocument doc = TestGraphs.Of([sm], [new GraphLink("m", "out", "o", "in")], "speed");

        var inst = new AnimationGraphInstance(AnimationGraphCompiler.Compile(doc).Graph!) { RootMotion = true };
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var events = new List<string>();

        inst.SetParam("speed", 1f);
        inst.Evaluate(skin, clips, 0.2f, pose, events.Add);
        inst.Evaluate(skin, clips, 0.2f, pose, events.Add);
        Assert.Contains("Step", events);
        Assert.Equal(0f, pose.Translations[0].X, 3); // Root zeroed by RootMotion
        Assert.True(inst.LastRootMotionDelta.X > 0f);
    }

    [Fact]
    public void AnimationSystemDrivesGraphFromVfs()
    {
        string dir = Path.Combine(Path.GetTempPath(), "weft-anim-graph-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "actor.wagh"), AnimationGraphRegistry.CreateDefaultGraph(AssetUid.None, "Walk").ToXml());
            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(dir, writable: false));
            var models = new ModelLibrary(files, new ContentLoader(files));
            using var world = new World();
            using var anim = new AnimationSystem(world, models);
            Entity e = world.CreateEntity("Actor");
            Assert.False(anim.SetGraph(e, "res://actor.wagh")); // no ModelRenderer
            Assert.Equal(0f, anim.GetParam(e, "speed"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
