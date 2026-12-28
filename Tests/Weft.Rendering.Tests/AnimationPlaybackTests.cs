using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>What the animation of an entity does over time: root motion, events, fades, graphs that change on disk, and IK on the skeletons models have.</summary>
public class AnimationPlaybackTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const float Step = 0.4f;

    private static SkeletonJoint Joint(string name, int parent, Vector3 rest) => new(name, parent, Matrix4x4.Identity, rest, Quaternion.Identity, Vector3.One);

    private static AnimationChannelData Moves(int joint, Vector3 from, Vector3 to) =>
        new(joint, "", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [from.X, from.Y, from.Z, to.X, to.Y, to.Z], 3);

    // Hips a metre up, whose clips walk 2 m and run 10 m in a second, and an arm of four joints: the third is a twist bone between the elbow and the hand.
    private static SkinData Skeleton() => new("Rig",
    [
        Joint("Hips", -1, new Vector3(0, 1, 0)),
        Joint("Upper", 0, new Vector3(0, 0, 0)),
        Joint("Lower", 1, new Vector3(1, 0, 0)),
        Joint("Twist", 2, new Vector3(0.5f, 0, 0)),
        Joint("Hand", 3, new Vector3(0.5f, 0, 0)),
    ]);

    private static AnimationClipData[] Clips() =>
    [
        new("Idle", 1f, [Moves(0, new Vector3(0, 1, 0), new Vector3(0, 1, 0))]),
        new("Walk", 1f, [Moves(0, new Vector3(0, 1, 0), new Vector3(2, 1, 0))]),
        new("Run", 1f, [Moves(0, new Vector3(0, 1, 0), new Vector3(10, 1, 0))]),
        new("Raised", 1f, [Moves(0, new Vector3(0, 5, 0), new Vector3(0, 5, 0))]),
    ];

    private static string Graph(string type, params (string Name, string Value)[] properties) => TestGraphs.Of(TestGraphs.Node("n", type, properties)).ToXml();

    private static string Machine(params GraphNode[] states) => TestGraphs.Of(TestGraphs.Machine(states)).ToXml();

    private static readonly string s_walkThenRun = TestGraphs.Of(
        TestGraphs.Machine([TestGraphs.State("Walk", "Walk", events: TestGraphs.At(0.3f, "Step")), TestGraphs.State("Run", "Run")], TestGraphs.Goes("Walk", "Run", "speed", TransitionCompare.Greater, "0.5", 0.4f)), "speed").ToXml();

    private static AnimationGraphInstance Instance(string xml)
    {
        AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(GraphDocument.Parse(xml, "test.wagh", AssetFormats.AnimationGraph));
        Assert.True(result.Success, string.Join(" ", result.Diagnostics));
        return new AnimationGraphInstance(result.Graph!);
    }

    [Fact]
    public void RootMotionWalksOnThroughTheEndOfALoop()
    {
        SkinData skin = Skeleton();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        AnimationGraphInstance graph = Instance(Graph("clip.sample", ("clip", "Walk")));
        graph.RootMotion = true;
        for (int i = 0; i < 8; i++)
        {
            graph.Evaluate(skin, Clips(), Step, pose);
            Assert.Equal(new Vector3(0.8f, 0f, 0f), Rounded(graph.LastRootMotionDelta));
            Assert.Equal(new Vector3(0f, 1f, 0f), pose.Translations[0]);   // the hips stay at their height
        }

        graph.Evaluate(skin, Clips(), 2.5f, pose);   // more than two loops in a frame
        Assert.Equal(new Vector3(5f, 0f, 0f), Rounded(graph.LastRootMotionDelta));

        AnimationGraphInstance back = Instance(Graph("clip.sample", ("clip", "Walk"), ("speed", "-1")));
        back.RootMotion = true;
        back.Evaluate(skin, Clips(), Step, pose);
        Assert.Equal(new Vector3(-0.8f, 0f, 0f), Rounded(back.LastRootMotionDelta));
    }

    [Fact]
    public void RootMotionIsBlendedAsThePosesAreAndDoesNotJumpWhenTheStateChanges()
    {
        SkinData skin = Skeleton();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        AnimationGraphInstance graph = Instance(s_walkThenRun);
        graph.RootMotion = true;
        for (int i = 0; i < 9; i++)
        {
            graph.Evaluate(skin, Clips(), 0.1f, pose);
            Assert.Equal(0.2f, graph.LastRootMotionDelta.X, 3);
        }

        // 0.2 m a step becomes 1 m a step, a quarter of the way in each of the four steps of the transition.
        graph.SetParam("speed", 1f);
        foreach (float expected in new[] { 0.4f, 0.6f, 0.8f, 1f, 1f })
        {
            graph.Evaluate(skin, Clips(), 0.1f, pose);
            Assert.Equal(expected, graph.LastRootMotionDelta.X, 3);
        }
    }

    [Fact]
    public void RootMotionOfAJointBelowOthersIsInTheSpaceOfTheModel()
    {
        var skin = new SkinData("Rig", [Joint("Armature", -1, Vector3.Zero) with { RestRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), RestScale = new Vector3(0.5f) }, Joint("Hips", 0, new Vector3(0, 1, 0))]);
        AnimationClipData[] clips = [new("Walk", 1f, [Moves(1, new Vector3(0, 1, 0), new Vector3(2, 1, 0))])];
        AnimationGraphInstance graph = Instance(Graph("clip.sample", ("clip", "Walk")));
        graph.RootMotion = true;
        graph.RootJointIndex = 1;
        graph.Evaluate(skin, clips, 0.5f, AnimationPose.FromRestPose(skin));
        Assert.Equal(new Vector3(0f, 0f, -0.5f), Rounded(graph.LastRootMotionDelta));
    }

    private static Vector3 Rounded(Vector3 v) => new(MathF.Round(v.X, 3) + 0f, MathF.Round(v.Y, 3) + 0f, MathF.Round(v.Z, 3) + 0f);

    [Theory]
    [InlineData(true, 1f, 0f, 2)]        // at the beginning of the state, and of the second loop
    [InlineData(false, 1f, 0f, 1)]
    [InlineData(false, 1f, 1f, 1)]
    [InlineData(true, 1f, 0.25f, 1)]
    [InlineData(true, -1f, 0.25f, 1)]     // backward
    [InlineData(true, -1f, 0.95f, 2)]
    public void AnEventFiresEachTimeItsMomentIsPlayed(bool loop, float speed, float time, int expected)
    {
        SkinData skin = Skeleton();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        AnimationGraphInstance graph = Instance(Machine(TestGraphs.State("Walk", "Walk", loop, speed, TestGraphs.At(time, "Now"))));
        var fired = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            graph.Evaluate(skin, Clips(), 0.09f, pose, fired.Add);
        }

        Assert.Equal(expected, fired.Count);
    }

    [Fact]
    public void AClipWithNoWeightKeepsItsTime()
    {
        SkinData skin = Skeleton();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        GraphDocument doc = TestGraphs.Of(
            [TestGraphs.Node("a", "clip.sample", ("clip", "Idle")), TestGraphs.Node("b", "clip.sample", ("clip", "Walk")), TestGraphs.Node("l", "blend.lerp", ("param", "w"))],
            [new GraphLink("a", "out", "l", "a"), new GraphLink("b", "out", "l", "b"), new GraphLink("l", "out", "o", "in")], "w");
        AnimationGraphInstance graph = Instance(doc.ToXml());
        graph.SetParam("w", 0f);
        graph.Evaluate(skin, Clips(), 0.5f, pose);
        Assert.Equal(0f, pose.Translations[0].X, 3);
        graph.SetParam("w", 1f);
        graph.Evaluate(skin, Clips(), 0.25f, pose);
        Assert.Equal(1.5f, pose.Translations[0].X, 3);
    }

    /// <summary>A game folder with a skinned model, its library and the animation system, without a GPU unless the test attaches one.</summary>
    private sealed class Stage : IDisposable
    {
        private readonly List<string> _imported = [];

        public Stage()
        {
            Folder = Directory.CreateTempSubdirectory("weft-animation").FullName;
            WriteModel("actor", Skeleton());
            Files.Mount("res://", new DirectorySource(Folder));
            Models = new ModelLibrary(Files, new ContentLoader(Files));
            Animation = new AnimationSystem(World, Models);
        }

        public string Folder { get; }

        public VirtualFileSystem Files { get; } = new();

        public ModelLibrary Models { get; }

        public World World { get; } = new();

        public AnimationSystem Animation { get; }

        public void WriteModel(string name, SkinData skin)
        {
            Vertex[] vertices = [new() { Position = Vector3.Zero, Normal = Vector3.UnitZ }, new() { Position = Vector3.UnitX, Normal = Vector3.UnitZ }, new() { Position = Vector3.UnitY, Normal = Vector3.UnitZ }];
            var mesh = new MeshData("body", vertices, [0, 1, 2], 0, Vector3.Zero, new Vector3(1, 1, 0)) { SkinVertices = [new(0, 0, 0, 0, Vector4.UnitX), new(0, 0, 0, 0, Vector4.UnitX), new(0, 0, 0, 0, Vector4.UnitX)] };
            var model = new ModelData
            {
                Name = name,
                Meshes = [mesh],
                Instances = [new MeshInstance(0, Matrix4x4.Identity, SkinIndex: 0)],
                Materials = [new MaterialData { Name = "m", Unlit = true }],
                Textures = [],
                Lights = [],
                Skins = [skin],
                Animations = Clips(),
                BoundsMin = Vector3.Zero,
                BoundsMax = new Vector3(1, 1, 0),
            };
            Directory.CreateDirectory(Path.Combine(Folder, "imported"));
            File.WriteAllBytes(Path.Combine(Folder, "imported", name + ".gltf.wmdl"), WmdlFile.Write(model));
            _imported.Add($"<Import source=\"{name}.gltf\" artifact=\"imported/{name}.gltf.wmdl\" key=\"\"/>");
            File.WriteAllText(Path.Combine(Folder, "imported", "index.xml"), $"<Imports version=\"1\">{string.Concat(_imported)}</Imports>");
        }

        public void WriteGraph(string name, string xml) => File.WriteAllText(Path.Combine(Folder, name + ".wagh"), xml);

        public Entity Spawn(string model = "actor")
        {
            Entity entity = World.CreateEntity();
            World.Set(entity, new ModelRenderer { Model = Models.Load($"res://{model}.gltf") });
            return entity;
        }

        /// <summary>Where joint <paramref name="joint"/> is in the model's space (the inverse bind matrices of the test's skins are the identity).</summary>
        public Vector3 At(Entity entity, int joint) => Animation.GetSkinMatrices(entity).Span[joint].Translation;

        public void Dispose()
        {
            Animation.Dispose();
            World.Dispose();
            Models.Dispose();
            Directory.Delete(Folder, recursive: true);
        }
    }

    [Fact]
    public void AGraphPlaysFiresItsEventsAndIsReplacedWhenItsFileIs()
    {
        using var stage = new Stage();
        stage.WriteGraph("actor", Machine(TestGraphs.State("Walk", "Walk", events: TestGraphs.At(0.3f, "Step"))));
        Entity actor = stage.Spawn();
        var fired = new List<string>();
        stage.Animation.EventFired.Connect((entity, name) =>
        {
            Assert.Equal(actor, entity);
            fired.Add(name);
        });

        stage.Animation.SetRootMotion(actor, true, "Hips");   // before the graph is set
        Assert.True(stage.Animation.SetGraph(actor, "res://actor.wagh"));
        stage.Animation.SetParam(actor, "speed", 3f);
        stage.Animation.Update(Step);
        Assert.Equal(["Step"], fired);
        Assert.Equal(0.8f, stage.Animation.RootMotionDelta(actor).X, 3);

        // A file that does not compile changes nothing; one that does is played at once, with the parameters and the root motion as they were.
        stage.WriteGraph("actor", Machine(TestGraphs.State("Run", "")));
        Assert.False(stage.Models.AnimationGraphs.Reload("res://actor.wagh"));
        stage.Animation.Update(Step);
        Assert.Equal(0.8f, stage.Animation.RootMotionDelta(actor).X, 3);
        stage.WriteGraph("actor", Machine(TestGraphs.State("Run", "Run")));
        Assert.True(stage.Models.AnimationGraphs.Reload("res://actor.wagh"));
        stage.Animation.Update(Step);
        Assert.Equal(4f, stage.Animation.RootMotionDelta(actor).X, 3);
        Assert.Equal(3f, stage.Animation.GetParam(actor, "speed"));
        Assert.False(stage.Models.AnimationGraphs.Reload("res://other.wagh"));
    }

    [Fact]
    public void ClipsWithoutAGraphHaveRootMotionToo()
    {
        using var stage = new Stage();
        Entity actor = stage.Spawn();
        AnimationSystem animation = stage.Animation;
        animation.SetRootMotion(actor, true, "Hips", turn: true);
        Assert.True(animation.Play(actor, "Walk"));
        for (int i = 0; i < 4; i++) // past its end
        {
            animation.Update(0.3f);
            Assert.Equal(0.6f, animation.RootMotionDelta(actor).X, 3);
            Assert.Equal(new Vector3(0, 1, 0), stage.At(actor, 0));
        }

        Assert.Equal(Quaternion.Identity, animation.RootMotionTurn(actor));
        Assert.True(animation.CrossFade(actor, "Run", 0.2f));
        animation.Update(0.1f);
        Assert.Equal(0.6f, animation.RootMotionDelta(actor).X, 3); // half of a walk and half of a run
        animation.Update(0.1f);
        Assert.Equal(1f, animation.RootMotionDelta(actor).X, 3);
        Assert.True(animation.PlayAction(actor, "Walk", fade: 0f));
        animation.Update(0.1f);
        Assert.Equal(0.2f, animation.RootMotionDelta(actor).X, 3); // the action alone
        Assert.True(animation.StopAction(actor, fade: 0f));

        animation.Update(0.1f);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            animation.Update(0.05f);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        Assert.True(animation.Play(actor, "Walk", loop: false));
        animation.Update(0.75f);
        animation.Update(0.75f);
        Assert.Equal(0.5f, animation.RootMotionDelta(actor).X, 3); // to its end
        animation.Update(0.75f);
        Assert.Equal(Vector3.Zero, animation.RootMotionDelta(actor));
        animation.SetRootMotion(actor, false);
        animation.Update(0f);
        Assert.Equal((new Vector3(2, 1, 0), Vector3.Zero), (stage.At(actor, 0), animation.RootMotionDelta(actor)));
    }

    [Fact]
    public void AnEntityWithRootMotionMovesInTheFrameOfItsPose()
    {
        using var stage = new Stage();
        Entity actor = stage.Spawn();
        World world = stage.World;
        AnimationSystem animation = stage.Animation;
        Entity crew = world.CreateEntity("crew");
        Entity hat = world.CreateEntity("hat");
        world.SetParent(actor, crew);
        world.SetParent(hat, actor);
        world.Set(crew, Transform.Identity with { Position = new Double3(10, 0, 0) });
        world.Set(actor, Transform.Identity with { Scale = new Vector3(2f), Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2) });
        world.Set(hat, Transform.Identity with { Position = new Double3(0, 1, 0) });
        world.Set(actor, new RootMotion());
        Assert.True(animation.Play(actor, "Walk"));
        world.Progress(0.3f);
        animation.Update(0.3f);

        // The walk goes along x, which the entity has turned to -z, and is twice as big.
        Assert.Equal(new Vector3(0, 1, 0), stage.At(actor, 0));
        Vector3 at = (Vector3)world.Get<Transform>(actor).Position;
        Assert.Equal((0f, 0f, -1.2f), (MathF.Round(at.X, 4), MathF.Round(at.Y, 4), MathF.Round(at.Z, 4)));
        Assert.Equal(0.6f, animation.RootMotionDelta(actor).X, 3);
        Vector3 above = (Vector3)world.Get<WorldTransform>(hat).Position; // the frame is drawn with it
        Assert.Equal((10f, 2f, -1.2f), (MathF.Round(above.X, 4), MathF.Round(above.Y, 4), MathF.Round(above.Z, 4)));

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            animation.Update(0.05f);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        world.Set(actor, new RootMotion { Joint = stage.Models.Joints.IdOf("Tail") }); // no such joint: the clip stays in the pose
        Double3 stopped = world.Get<Transform>(actor).Position;
        animation.Update(0.1f);
        Assert.Equal(stopped, world.Get<Transform>(actor).Position);
        Assert.NotEqual(new Vector3(0, 1, 0), stage.At(actor, 0));
        world.Remove<RootMotion>(actor);
        animation.Update(0.1f);
        Assert.Equal(stopped, world.Get<Transform>(actor).Position);
    }

    [Theory]
    [InlineData(0.1f)]
    [InlineData(0.037f)]
    public void AnActionBringsTheEntityToAPlace(float frame)
    {
        using var stage = new Stage();
        Entity actor = stage.Spawn();
        World world = stage.World;
        AnimationSystem animation = stage.Animation;
        world.Set(actor, new Transform(new Double3(5e6, 1, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.4f), new Vector3(1.5f)));
        var ledge = new Double3(5e6 + 2, 3.25, 1);
        var facing = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -2.5f);
        Assert.False(animation.WarpAction(actor, ledge, 0.2f, 0.6f)); // nothing plays
        Assert.True(animation.PlayAction(actor, "Walk", fade: 0.3f));
        Assert.False(animation.WarpAction(actor, ledge, 0.2f, 0.6f)); // nothing moves it
        world.Set(actor, new RootMotion());
        Assert.False(animation.WarpAction(actor, ledge, 0.2f, 0.6f, slot: "arms"));
        Assert.True(animation.WarpAction(actor, default, 0.3f, 0.5f));
        Assert.True(animation.WarpAction(actor, ledge, 0.2f, 0.6f, facing)); // instead of the one before
        Assert.Throws<Weft.Reflection.ValueException>(() => animation.WarpAction(actor, ledge, 0.6f, 0.6f));
        Assert.Throws<Weft.Reflection.ValueException>(() => animation.WarpAction(actor, new Double3(double.NaN, 0, 0), 0f, 0.6f));

        Double3 last = world.Get<Transform>(actor).Position;
        double longest = 0;
        while (animation.ActionTime(actor) < 0.6f - 1e-5f)
        {
            animation.Update(MathF.Min(frame, 0.6f - animation.ActionTime(actor)));
            Double3 now = world.Get<Transform>(actor).Position;
            longest = Math.Max(longest, (now - last).Length());
            last = now;
        }

        Transform there = world.Get<Transform>(actor);
        Assert.InRange((there.Position - ledge).Length(), 0, 2e-3);
        Assert.InRange(MathF.Abs(Quaternion.Dot(there.Rotation, facing)), 0.99999f, 1.00001f);
        Assert.InRange(longest, 0, 14 * frame); // about four metres in 0.4 seconds: evenly, with no jump at the end
        float before = animation.ActionTime(actor);
        animation.Update(0.1f);
        Vector3 on = Vector3.Transform((Vector3)(world.Get<Transform>(actor).Position - there.Position), Quaternion.Conjugate(there.Rotation));
        Assert.Equal(1.5f * 2f * (animation.ActionTime(actor) - before), on.X, 2e-3f); // the rest of the clip as it was made
    }

    [Fact]
    public void AGraphIsReadAgainWhenOneThatItUsesChanges()
    {
        using var stage = new Stage();
        string uses = TestGraphs.Of(TestGraphs.Node("u", "graph.use", ("graph", "res://legs.wagh")), "speed").ToXml();
        stage.WriteGraph("actor", uses);
        stage.WriteGraph("legs", uses);                                             // which uses itself
        Entity actor = stage.Spawn();
        stage.Animation.SetRootMotion(actor, true);
        Assert.False(stage.Animation.SetGraph(actor, "res://actor.wagh"));
        stage.WriteGraph("legs", Machine(TestGraphs.State("Walk", "Walk")));
        Assert.True(stage.Models.AnimationGraphs.Reload("res://legs.wagh"));
        stage.Animation.SetParam(actor, "speed", 3f);
        stage.Animation.Update(0.1f);
        Assert.Equal(0.2f, stage.Animation.RootMotionDelta(actor).X, 3);

        stage.WriteGraph("legs", Machine(TestGraphs.State("Run", "")));             // which is wrong: the old one stays, and is replaced once it is right
        Assert.False(stage.Models.AnimationGraphs.Reload("res://legs.wagh"));
        stage.Animation.Update(0.1f);
        Assert.Equal(0.2f, stage.Animation.RootMotionDelta(actor).X, 3);
        stage.WriteGraph("legs", Machine(TestGraphs.State("Run", "Run")));
        Assert.True(stage.Models.AnimationGraphs.Reload("res://legs.wagh"));
        stage.Animation.Update(0.1f);
        Assert.Equal(1f, stage.Animation.RootMotionDelta(actor).X, 3);
        Assert.Equal(3f, stage.Animation.GetParam(actor, "speed"));
    }

    [Fact]
    public void AGraphThatDoesNotLoadIsPlayedOnceItsFileIsRight()
    {
        using var stage = new Stage();
        Entity actor = stage.Spawn();
        stage.WriteGraph("actor", Machine(TestGraphs.State("Run", "")));
        Assert.False(stage.Animation.SetGraph(actor, "res://actor.wagh"));
        stage.WriteGraph("actor", Machine(TestGraphs.State("Run", "Run")));
        Assert.True(stage.Models.AnimationGraphs.Reload("res://actor.wagh"));
        stage.Animation.Update(0.5f);
        Assert.Equal(5f, stage.At(actor, 0).X, 3);
    }

    private static readonly string s_jumper = (TestGraphs.Of(
        TestGraphs.Machine(
            [TestGraphs.State("Idle", "Idle"), TestGraphs.State("Walk", "Walk"), TestGraphs.State("Jump", "Raised", loop: false)],
            TestGraphs.Goes("Idle", "Walk", "walks", TransitionCompare.Equal, "true", 0f),
            TestGraphs.Goes("Walk", "Jump", "jump", TransitionCompare.Equal, "true", 0.5f),
            new GraphTransition("Jump", "Idle") { Exit = 1f })) with
    {
        Parameters = [new("walks", GraphParameterType.Boolean), new("jump", GraphParameterType.Trigger), new("lives", GraphParameterType.Integer, "3")],
    }).ToXml();

    [Fact]
    public void ScriptsSetFlagsAndTriggersAndAskForTheState()
    {
        using var stage = new Stage();
        stage.WriteGraph("actor", s_jumper);
        Entity actor = stage.Spawn();
        AnimationSystem animation = stage.Animation;
        Assert.False(animation.SetFlag(actor, "walks", true));            // no graph yet
        Assert.Equal("", animation.State(actor));
        Assert.True(animation.SetGraph(actor, "res://actor.wagh"));
        Assert.Equal("", animation.State(actor));                         // before its first frame
        Assert.True(animation.SetTrigger(actor, "jump"));
        Assert.True(animation.GetFlag(actor, "jump"));
        Assert.True(animation.ResetTrigger(actor, "jump"));
        Assert.False(animation.GetFlag(actor, "jump"));
        animation.Update(0.1f);
        Assert.Equal("Idle", animation.State(actor));

        Assert.True(animation.SetFlag(actor, "walks", true));
        animation.Update(0.1f);
        Assert.Equal(("Walk", "Walk", ""), (animation.State(actor), animation.State(actor, "m"), animation.State(actor, "other")));
        animation.Update(0.1f);
        Assert.Equal("Walk", animation.State(actor));                     // the trigger that was taken back does nothing
        Assert.True(animation.SetTrigger(actor, "jump"));
        animation.Update(0.1f);
        Assert.Equal("Jump", animation.State(actor));                     // while it fades to it
        Assert.False(animation.GetFlag(actor, "jump"));

        Assert.Equal(3f, animation.GetParam(actor, "lives"));
        Assert.True(animation.SetParam(actor, "lives", 1.7f));
        Assert.Equal(2f, animation.GetParam(actor, "lives"));
    }

    /// <summary>The messages that name something: the log is everybody's.</summary>
    private sealed class LogOf(string name) : ILogSink
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public void Write(in LogEntry entry)
        {
            if (entry.Message.Contains(name, StringComparison.Ordinal))
            {
                Messages.Enqueue(entry.Message);
            }
        }
    }

    [Fact]
    public void AParameterThatTheGraphDoesNotHaveIsLoggedOnce()
    {
        using var stage = new Stage();
        string name = $"g{Guid.NewGuid():N}";
        stage.WriteGraph(name, s_jumper);
        Entity actor = stage.Spawn(), other = stage.Spawn();
        var log = new LogOf(name);
        Log.AddSink(log);
        try
        {
            Assert.True(stage.Animation.SetGraph(actor, $"res://{name}.wagh"));
            Assert.True(stage.Animation.SetGraph(other, $"res://{name}.wagh"));
            for (int i = 0; i < 3; i++)
            {
                Assert.False(stage.Animation.SetFlag(actor, "walk", true));
                Assert.False(stage.Animation.SetFlag(other, "walk", true));
                Assert.True(stage.Animation.SetTrigger(actor, "walks"));
            }
        }
        finally
        {
            Log.RemoveSink(log);
        }

        Assert.Equal(
            [
                $"The animation graph res://{name}.wagh has no parameter 'walk', which a script sets: it has 'walks', 'jump', 'lives'.",
                $"The animation graph res://{name}.wagh has a parameter 'walks' that is no trigger, which a script sets as one: it stays set.",
            ],
            log.Messages);
    }

    [Fact]
    public void TheGraphOfTheAnimatorIsPlayedAndReplacedWithIt()
    {
        using var stage = new Stage();
        stage.WriteGraph("walk", Machine(TestGraphs.State("Walk", "Walk")));
        stage.WriteGraph("run", Machine(TestGraphs.State("Run", "Run")));
        Entity actor = stage.Spawn();
        stage.World.Set(actor, Animator.Play() with { Graph = stage.Animation.LoadGraph("res://walk.wagh") });
        stage.Animation.Update(0.5f);
        Assert.Equal(1f, stage.At(actor, 0).X, 3);
        stage.World.Set(actor, Animator.Play() with { Graph = stage.Animation.LoadGraph("res://run.wagh") });
        stage.Animation.Update(0.5f);
        Assert.Equal(("Run", 5f), (stage.Animation.State(actor), MathF.Round(stage.At(actor, 0).X, 3)));
        Assert.True(stage.Animation.SetGraph(actor, "res://run.wagh"));   // again: from its start
        stage.Animation.Update(0.25f);
        Assert.Equal(2.5f, stage.At(actor, 0).X, 3);
        stage.World.Set(actor, Animator.Play(1));
        stage.Animation.Update(0.5f);
        Assert.Equal(("", 1f), (stage.Animation.State(actor), MathF.Round(stage.At(actor, 0).X, 3)));
        Assert.Throws<FileNotFoundException>(() => stage.Animation.LoadGraph("res://none.wagh"));
        Assert.False(stage.Animation.SetGraph(actor, "res://none.wagh"));
        stage.WriteGraph("none", Machine(TestGraphs.State("Walk", "Walk")));
        Assert.True(stage.Animation.SetGraph(actor, "res://none.wagh"));  // now that it is there
    }

    [Fact]
    public void AClipIsNotPlayedUnderAGraphUntilTheGraphIsTakenOff()
    {
        using var stage = new Stage();
        stage.WriteGraph("actor", Machine(TestGraphs.State("Walk", "Walk")));
        Entity actor = stage.Spawn();
        Assert.True(stage.Animation.SetGraph(actor, "res://actor.wagh"));
        Assert.False(stage.Animation.Play(actor, "Run"));
        Assert.False(stage.Animation.CrossFade(actor, "Run", 0.2f));
        stage.Animation.Update(0.5f);
        Assert.Equal(1f, stage.At(actor, 0).X, 3);

        stage.Animation.ClearGraph(actor);
        Assert.True(stage.Animation.Play(actor, "Run"));
        stage.Animation.Update(0.5f);
        Assert.Equal(5f, stage.At(actor, 0).X, 3);
    }

    [Fact]
    public void ACrossFadeGoesThroughTheMiddleAndIsNotCutShort()
    {
        using var stage = new Stage();
        Entity actor = stage.Spawn();
        Assert.True(stage.Animation.Play(actor, "Idle"));
        stage.Animation.Update(0.1f);
        Assert.Equal(1f, stage.At(actor, 0).Y, 3);
        Assert.True(stage.Animation.CrossFade(actor, "Raised", 2f, loop: false));
        stage.Animation.Update(0.5f);
        Assert.Equal(2f, stage.At(actor, 0).Y, 3);
        stage.Animation.Update(0.75f);   // the clip ends inside the fade
        Assert.False(stage.Animation.IsPlaying(actor));
        Assert.Equal(3.5f, stage.At(actor, 0).Y, 3);
        stage.Animation.Update(0.75f);
        Assert.Equal(5f, stage.At(actor, 0).Y, 3);
    }

    [Fact]
    public void AnArmWithATwistBoneReachesItsTarget()
    {
        using var stage = new Stage();
        Entity actor = stage.Spawn();
        var target = new Vector3(0.6f, 2f, 0.3f);
        Assert.False(stage.Animation.SetTwoBoneIk(actor, "Upper", "Hand", "Lower", target, Vector3.UnitY));   // not one below the other
        Assert.False(stage.Animation.SetTwoBoneIk(actor, "Upper", "Upper", "Hand", target, Vector3.UnitY));
        Assert.True(stage.Animation.SetTwoBoneIk(actor, "Upper", "Lower", "Hand", target, new Vector3(0, 5, 0)));
        stage.Animation.Update(0f);
        Assert.True(Vector3.Distance(target, stage.At(actor, 4)) < 1e-3f, $"the hand is at {stage.At(actor, 4)}");
        Assert.Equal(1f, Vector3.Distance(stage.At(actor, 1), stage.At(actor, 2)), 3);
        Assert.Equal(0.5f, Vector3.Distance(stage.At(actor, 2), stage.At(actor, 3)), 3);
    }

    [Fact]
    public void IkFollowsItsJointsToAnotherModel()
    {
        using var stage = new Stage();
        SkinData skin = Skeleton();
        SkeletonJoint[] joints = skin.Joints;

        // The same arm in another order: as many joints, other indices.
        stage.WriteModel("other", new SkinData("Rig", [joints[0], joints[4] with { ParentIndex = 2 }, joints[3] with { ParentIndex = 3 }, joints[2] with { ParentIndex = 4 }, joints[1] with { ParentIndex = 0 }]));
        stage.WriteModel("armless", new SkinData("Rig", [joints[0], Joint("a", 0, Vector3.Zero), Joint("b", 1, Vector3.UnitX), Joint("c", 2, Vector3.UnitX), Joint("d", 3, Vector3.UnitX)]));
        Entity actor = stage.Spawn();
        var target = new Vector3(0.6f, 2f, 0.3f);
        Assert.True(stage.Animation.SetTwoBoneIk(actor, "Upper", "Lower", "Hand", target, new Vector3(0, 5, 0)));
        stage.Animation.Update(0f);
        stage.World.Set(actor, new ModelRenderer { Model = stage.Models.Load("res://other.gltf") });
        stage.Animation.Update(0f);
        Assert.True(Vector3.Distance(target, stage.At(actor, 1)) < 1e-3f, $"the hand is at {stage.At(actor, 1)}");
        stage.World.Set(actor, new ModelRenderer { Model = stage.Models.Load("res://armless.gltf") });
        stage.Animation.Update(0f);
        Assert.True(Vector3.Distance(new Vector3(3, 1, 0), stage.At(actor, 4)) < 1e-3f, $"at rest: {stage.At(actor, 4)}");
    }

    [Fact]
    public void AnAnimatedModelIsReadByTheWorkerAloneAndPlaysWhenItIsThere()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var stage = new Stage();
        stage.Models.Attach(renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        using var release = new ManualResetEventSlim();
        int reads = 0;
        stage.Models.WorkerHook = _ =>
        {
            Interlocked.Increment(ref reads);
            Assert.True(release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        };
        Entity actor = stage.Spawn();
        stage.World.Set(actor, new Animator { Clip = 1, Speed = 1f, Loop = true, Playing = true });
        for (int i = 0; i < 3; i++)
        {
            stage.Animation.Update(0.25f);
            Assert.True(stage.Animation.GetSkinMatrices(actor).IsEmpty);   // nothing was read on this thread
        }

        release.Set();
        Assert.True(stage.Models.WaitForLoads(TimeSpan.FromSeconds(30)));
        stage.Models.BeginFrame(null);
        stage.Animation.Update(0.25f);
        Assert.Equal(0.5f, stage.At(actor, 0).X, 3);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void WhatIsSaidBeforeTheModelIsReadIsKept()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var stage = new Stage();
        stage.Models.Attach(renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        using var release = new ManualResetEventSlim();
        stage.Models.WorkerHook = _ => Assert.True(release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        stage.WriteGraph("actor", s_walkThenRun);
        Entity byScript = stage.Spawn(), byScene = stage.Spawn();
        Assert.True(stage.Animation.SetGraph(byScript, "res://actor.wagh"));
        stage.World.Set(byScene, Animator.Play() with { Graph = stage.Animation.LoadGraph("res://actor.wagh") });
        foreach (Entity actor in new[] { byScript, byScene })
        {
            Assert.True(stage.Animation.SetParam(actor, "speed", 1f));
            stage.Animation.SetRootMotion(actor, true, "Hips");
        }

        stage.Animation.Update(0.25f);
        Assert.True(stage.Animation.GetSkinMatrices(byScript).IsEmpty);
        release.Set();
        Assert.True(stage.Models.WaitForLoads(TimeSpan.FromSeconds(30)));
        stage.Models.BeginFrame(null);
        stage.Animation.Update(0.1f);
        stage.Animation.Update(1f);
        foreach (Entity actor in new[] { byScript, byScene })
        {
            Assert.Equal(("Run", 1f), (stage.Animation.State(actor), stage.Animation.GetParam(actor, "speed")));
            Assert.True(stage.Animation.RootMotionDelta(actor).X > 5f);
            Assert.Equal(0f, stage.At(actor, 0).X, 3);
        }
    }

    [Fact]
    public void AnimatedEntitiesMakeNoGarbage()
    {
        using var stage = new Stage();
        stage.WriteGraph("actor", s_walkThenRun);
        for (int i = 0; i < 100; i++)
        {
            Entity actor = stage.Spawn();
            Assert.True(i % 2 == 0 ? stage.Animation.SetGraph(actor, "res://actor.wagh") : stage.Animation.Play(actor, "Walk"));
        }

        for (int i = 0; i < 40; i++)
        {
            stage.Animation.Update(1f / 60f);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            stage.Animation.Update(1f / 60f);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
