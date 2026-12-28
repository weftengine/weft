using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Rendering.Animation;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Blends over two parameters: a stand in the middle, and walks to the four sides.</summary>
public class AnimationBlend2DTests
{
    private static readonly Vector2[] s_points = [Vector2.Zero, Vector2.UnitY, -Vector2.UnitY, Vector2.UnitX, -Vector2.UnitX];
    private static readonly SkinData s_skin = new("rig", [new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)]);

    // Each clip moves the joint to the point it is at, and up by one while it plays, which they take 1, 2, 3... seconds for.
    private static readonly AnimationClipData[] s_clips = [.. s_points.Select(static (point, i) => new AnimationClipData($"Clip{i}", 1f + i,
        [new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f + i], [point.X, 0f, point.Y, point.X, 1f, point.Y], 3)]))];

    private static AnimationGraphInstance Walks(bool sync = false)
    {
        GraphNode[] nodes =
        [
            .. s_clips.Select(static (clip, i) => TestGraphs.Node($"c{i}", AnimationGraphRegistry.Clip, ("clip", clip.Name)) with { Events = [TestGraphs.At(0.5f * clip.Duration, clip.Name)] }),
            TestGraphs.Blend("b", AnimationGraphRegistry.Blend2D, s_points.Length, ("param", "x"), ("paramY", "y"), ("points", string.Join(", ", s_points.Select(static p => $"{p.X} {p.Y}"))), ("sync", sync ? "true" : "false")),
        ];
        GraphLink[] links = [.. s_clips.Select(static (_, i) => new GraphLink($"c{i}", "out", "b", $"p{i}")), new GraphLink("b", "out", "o", "in")];
        return new AnimationGraphInstance(AnimationGraphCompiler.Compile(TestGraphs.Of(nodes, links, "x", "y")).Graph!);
    }

    private static Vector3 Run(AnimationGraphInstance graph, Vector2 at, float dt, Action<string>? heard = null)
    {
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        graph.SetParam("x", at.X);
        graph.SetParam("y", at.Y);
        graph.Evaluate(s_skin, s_clips, dt, pose, heard);
        return pose.Translations[0];
    }

    [Fact]
    public void ThePoseIsThatOfThePlace()
    {
        AnimationGraphInstance graph = Walks();
        foreach (Vector2 point in s_points)
        {
            Vector3 alone = Run(graph, point, 0f);
            Assert.Equal(point, new Vector2(alone.X, alone.Z));
        }

        var random = new Random(4);
        for (int i = 0; i < 200; i++)
        {
            var at = new Vector2(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f); // inside of the four
            Vector3 mixed = Run(graph, at, 0.01f);
            Assert.Equal(at.X, mixed.X, 4);
            Assert.Equal(at.Y, mixed.Z, 4);
        }

        Vector3 outside = Run(graph, new Vector2(3f, 3f), 0f); // the middle of the edge between two sides
        Assert.Equal(0.5f, outside.X, 4);
        Assert.Equal(0.5f, outside.Z, 4);
    }

    [Fact]
    public void ThreePosesInStepTakeAsLongAsTheirShares()
    {
        AnimationGraphInstance graph = Walks(sync: true);
        var at = new Vector2(0.25f, 0.5f);       // a quarter of the stand (1 s), half of the walk ahead (2 s) and a quarter of the one aside (4 s)
        const float Length = (0.25f * 1f) + (0.5f * 2f) + (0.25f * 4f);

        Assert.Equal(0.4f, Run(graph, at, 0.4f * Length).Y, 4);
        Assert.Equal(0.8f, Run(graph, at, 0.4f * Length).Y, 4);
        Assert.Equal(0.8f, Run(graph, Vector2.Zero, 0f).Y, 4); // all of them are there, those that do not show too
        Assert.Equal(0.8f, Run(graph, -Vector2.UnitX, 0f).Y, 4);
    }

    [Theory]
    [InlineData(0.2f, 0.1f, "Clip0")]
    [InlineData(0.1f, 0.7f, "Clip1")]
    [InlineData(0.6f, 0.3f, "Clip3")]
    [InlineData(-0.6f, -0.3f, "Clip4")]
    public void OfTheThreeTheOneThatShowsMostTellsItsEvents(float x, float y, string expected)
    {
        var heard = new List<string>();
        AnimationGraphInstance graph = Walks(sync: true);
        for (int i = 0; i < 40 && heard.Count == 0; i++)
        {
            Run(graph, new Vector2(x, y), 0.1f, heard.Add);
        }

        Assert.Equal([expected], heard);
    }

    [Fact]
    public void ItMakesNoGarbage()
    {
        AnimationGraphInstance graph = Walks(sync: true);
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                graph.SetParam("x", MathF.Cos(i * 0.1f));
                graph.SetParam("y", 0.7f * MathF.Sin(i * 0.1f));
                graph.Evaluate(s_skin, s_clips, 0.02f, pose);
            }
        }

        Frames(100);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Frames(300);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
