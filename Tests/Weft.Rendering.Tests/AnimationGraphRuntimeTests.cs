using System.Collections.Generic;
using System.IO;
using System.Numerics;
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

    private static GraphNode WithProps(GraphNode node, params (string Key, string Value)[] props)
    {
        var list = new List<GraphProperty>();
        foreach ((string k, string v) in props)
        {
            list.Add(GraphProperty.Text(k, v));
        }

        return node with { Properties = list };
    }

    [Fact]
    public void Blend1DInterpolatesByParameter()
    {
        SkinData skin = TwoJointSkin();
        IReadOnlyList<AnimationClipData> clips = TestClips();
        GraphNode c0 = WithProps(AnimationGraphRegistry.CreateNode("c0", "clip.sample", 0f, 0f), ("clip", "Idle"));
        GraphNode c1 = WithProps(AnimationGraphRegistry.CreateNode("c1", "clip.sample", 0f, 0f), ("clip", "Walk"));
        GraphNode c2 = WithProps(AnimationGraphRegistry.CreateNode("c2", "clip.sample", 0f, 0f), ("clip", "Run"));
        GraphNode b = WithProps(AnimationGraphRegistry.CreateNode("b", "blend.1d", 0f, 0f), ("param", "speed"), ("thresholds", "0,1,2"));
        GraphNode o = AnimationGraphRegistry.CreateNode("o", "output.pose", 0f, 0f);
        var doc = new GraphDocument
        {
            Format = AssetFormats.AnimationGraph,
            Nodes = [c0, c1, c2, b, o],
            Links =
            [
                new GraphLink("c0", "out", "b", "p0"),
                new GraphLink("c1", "out", "b", "p1"),
                new GraphLink("c2", "out", "b", "p2"),
                new GraphLink("b", "out", "o", "in"),
            ],
        };

        CompiledAnimationGraph graph = AnimationGraphCompiler.Compile(doc).Graph!;
        var inst = new AnimationGraphInstance(graph);
        AnimationPose pose = AnimationPose.FromRestPose(skin);

        inst.SetParam("speed", 1.5f); // halfway between Walk (at t=0.5 -> 1.0) and Run (at t=0.5 -> 5.0) => 3.0
        inst.Evaluate(skin, clips, 0.5f, pose);
        Assert.Equal(3f, pose.Translations[0].X, 2);
    }

    [Fact]
    public void LayerBlendRespectsJointMask()
    {
        SkinData skin = TwoJointSkin();
        IReadOnlyList<AnimationClipData> clips = TestClips();
        GraphNode baseClip = WithProps(AnimationGraphRegistry.CreateNode("c0", "clip.sample", 0f, 0f), ("clip", "Idle"));
        GraphNode layerClip = WithProps(AnimationGraphRegistry.CreateNode("c1", "clip.sample", 0f, 0f), ("clip", "WaveArm"));
        GraphNode layer = WithProps(AnimationGraphRegistry.CreateNode("l", "blend.additive", 0f, 0f), ("weight", "1"), ("maskJoint", "Arm"));
        GraphNode o = AnimationGraphRegistry.CreateNode("o", "output.pose", 0f, 0f);
        var doc = new GraphDocument
        {
            Format = AssetFormats.AnimationGraph,
            Nodes = [baseClip, layerClip, layer, o],
            Links =
            [
                new GraphLink("c0", "out", "l", "base"),
                new GraphLink("c1", "out", "l", "layer"),
                new GraphLink("l", "out", "o", "in"),
            ],
        };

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
        GraphNode sm = WithProps(
            AnimationGraphRegistry.CreateNode("sm", "state.machine", 0f, 0f),
            ("defaultState", "Idle"),
            ("states", "Idle:Idle:true:1;Walk:Walk:true:1"),
            ("transitions", "Idle->Walk:speed>0.5:0.2"),
            ("events", "Walk@0.3:Step"));
        GraphNode o = AnimationGraphRegistry.CreateNode("o", "output.pose", 0f, 0f);
        var doc = new GraphDocument
        {
            Format = AssetFormats.AnimationGraph,
            Nodes = [sm, o],
            Links = [new GraphLink("sm", "out", "o", "in")],
        };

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
            using var anim = new AnimationSystem(world, models, files);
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
