using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Graphs;
using Weft.Rendering.Animation;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Clips that play once over a pose: how they come, go and take each other's place, and where a graph shows them.</summary>
public class ActionPlayerTests
{
    private const float Step = 0.1f;

    private static readonly SkinData s_skin = new("Rig",
    [
        new SkeletonJoint("Hips", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
        new SkeletonJoint("Arm", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
        new SkeletonJoint("Hand", 1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
    ]);

    // A second each. Every joint of Ten and Twenty is at that X all the time; Walk moves the hips by 2, Dash by 10, Rise lifts the arm from 3 to 5.
    private static readonly AnimationClipData[] s_clips =
    [
        new("Ten", 1f, [.. Enumerable.Range(0, 3).Select(static joint => Moves(joint, new Vector3(10, 0, 0), new Vector3(10, 0, 0)))]),
        new("Twenty", 1f, [.. Enumerable.Range(0, 3).Select(static joint => Moves(joint, new Vector3(20, 0, 0), new Vector3(20, 0, 0)))]),
        new("Walk", 1f, [Moves(0, Vector3.Zero, new Vector3(2, 0, 0))]),
        new("Dash", 1f, [Moves(0, Vector3.Zero, new Vector3(10, 0, 0))]),
        new("Rise", 1f, [Moves(1, new Vector3(0, 3, 0), new Vector3(0, 5, 0))]),
        new("Still", 0f, [Moves(0, new Vector3(7, 0, 0), new Vector3(7, 0, 0))]),
    ];

    private readonly ActionPlayer _actions = new();
    private readonly AnimationPose _pose = AnimationPose.FromRestPose(s_skin);

    private static AnimationChannelData Moves(int joint, Vector3 from, Vector3 to) =>
        new(joint, "", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [from.X, from.Y, from.Z, to.X, to.Y, to.Z], 3);

    // The X of a joint after the actions have moved on, over the rest pose, which is 0.
    private float X(float seconds = Step, int joint = 0)
    {
        _actions.Advance(s_skin, s_clips, null, seconds);
        _pose.ResetToRestPose(s_skin);
        _actions.ShowOthers([], _pose, 0, rootMotion: false);
        return MathF.Round(_pose.Translations[joint].X, 3);
    }

    private float[] Xs(int steps) => [.. Enumerable.Range(0, steps).Select(_ => X())];

    private List<ActionEnd> Ended()
    {
        var ended = new List<ActionEnd>();
        while (_actions.TakeEnded(out ActionEnd end))
        {
            ended.Add(end);
        }

        return ended;
    }

    [Fact]
    public void AnActionFadesInPlaysOnceAndFadesOut()
    {
        _actions.Play("Ten", fade: 0.2f);
        Assert.Equal([5f, 10f, 10f, 10f, 10f, 10f, 10f, 10f, 5f], Xs(9));
        Assert.Equal("Ten", _actions.ClipIn());
        Assert.Equal(0.9f, _actions.TimeIn(), 3);
        Assert.Empty(Ended());
        Assert.Equal(0f, X());
        Assert.Equal([new ActionEnd("Ten", true)], Ended());
        Assert.Null(_actions.ClipIn());
        Assert.Equal(-1f, _actions.TimeIn());
        Assert.Equal(0f, X());
        Assert.True(_actions.IsIdle);
        Assert.Empty(Ended());
    }

    [Fact]
    public void WithoutAFadeItIsThereAtOnceUntilItsLastFrame()
    {
        _actions.Play("Ten");
        Assert.Equal([10f, 10f], [X(0.5f), X(0.5f)]);
        Assert.Equal([new ActionEnd("Ten", true)], Ended());
        _actions.Play("Twenty"); // when its end was told: nothing of the pose below shows between the two
        Assert.Equal(20f, X());
    }

    [Fact]
    public void AnotherTakesItsPlaceWithoutTheBodyShowingThrough()
    {
        _actions.Play("Ten", fade: 0.2f);
        _ = Xs(3);
        _actions.Play("Twenty", fade: 0.2f);
        Assert.Equal([15f, 20f, 20f], Xs(3));
        Assert.Equal([new ActionEnd("Ten", false)], Ended());
        Assert.Equal("Twenty", _actions.ClipIn());

        // One that had come half of the way stays there under the next.
        Assert.True(_actions.Stop());
        _ = X();
        _ = Ended();
        _actions.Play("Ten", fade: 0.4f);
        Assert.Equal(2.5f, X());
        _actions.Play("Twenty", fade: 0.2f);
        Assert.Equal([12.5f, 20f], Xs(2));
    }

    [Fact]
    public void ForAnotherPartOfTheBodyTheOneBeforeFadesOut()
    {
        _actions.Play("Ten", fade: 0.2f);
        _ = Xs(3);
        _actions.Play("Twenty", fade: 0.2f, mask: "Arm");
        _actions.Advance(s_skin, s_clips, null, Step);
        _pose.ResetToRestPose(s_skin);
        _actions.ShowOthers([], _pose, 0, rootMotion: false);
        Assert.Equal((5f, 12.5f, 12.5f), (_pose.Translations[0].X, _pose.Translations[1].X, _pose.Translations[2].X));
        Assert.Equal(0f, X());
        Assert.Equal(20f, X(joint: 2));
    }

    [Fact]
    public void ManyInARowKeepNoMoreThanAFew()
    {
        for (int i = 0; i < 40; i++)
        {
            _actions.Play(i % 2 == 0 ? "Ten" : "Twenty", fade: 0.9f);
            _ = X(0.01f);
        }

        Assert.Equal(39, Ended().Count);
        Assert.InRange(X(0.01f), 0f, 20f);
        _ = X(1f);
        _ = X();
        Assert.True(_actions.IsIdle);
        Assert.Equal([new ActionEnd("Twenty", true)], Ended());
    }

    [Fact]
    public void ItIsStoppedAtOnceOrOverTime()
    {
        Assert.False(_actions.Stop());
        _actions.Play("Ten");
        _ = X();
        Assert.True(_actions.Stop(fade: 0.4f));
        Assert.False(_actions.Stop(fade: 0.4f)); // it does already
        Assert.Null(_actions.ClipIn());
        Assert.Equal([7.5f, 5f, 2.5f, 0f], Xs(4));
        Assert.Equal([new ActionEnd("Ten", false)], Ended());
        Assert.True(_actions.IsIdle);

        _actions.Play("Ten");
        _ = X();
        Assert.True(_actions.Stop());
        Assert.Equal(0f, X());
        _actions.Play("Ten");
        Assert.True(_actions.Stop()); // before it began
        Assert.Equal(0f, X());
        Assert.Equal([new ActionEnd("Ten", false), new ActionEnd("Ten", false)], Ended());
    }

    [Fact]
    public void SlotsPlayBesideEachOther()
    {
        _actions.Play("Ten", slot: "body");
        _actions.Play("Twenty", slot: "arm", mask: "Arm");
        Assert.Equal((10f, 20f), (X(), X(0f, joint: 1)));
        Assert.Equal(("Ten", "Twenty", null), (_actions.ClipIn("body"), _actions.ClipIn("arm"), _actions.ClipIn()));
        Assert.True(_actions.Stop("arm"));
        Assert.Equal((10f, 10f), (X(), X(0f, joint: 1)));
    }

    [Theory]
    [InlineData(1f, 3.2f, 3.4f)]
    [InlineData(2f, 3.4f, 3.8f)]
    [InlineData(-1f, 4.8f, 4.6f)]
    [InlineData(0f, 3f, 3f)]
    [InlineData(float.NaN, 3.2f, 3.4f)]
    public void ItPlaysAtItsSpeed(float speed, float first, float second)
    {
        _actions.Play("Rise", speed: speed);
        _ = X();
        Assert.Equal(first, _pose.Translations[1].Y, 3);
        _ = X();
        Assert.Equal(second, _pose.Translations[1].Y, 3);
    }

    [Fact]
    public void AtNoSpeedItIsShownAsFarAsAScriptSays()
    {
        _actions.Play("Rise", speed: 0f);
        Assert.False(_actions.SetTime("", 0.5f)); // it has not begun
        _ = X();
        Assert.True(_actions.SetTime("", 0.5f));
        _ = X(100f);
        Assert.Equal(4f, _pose.Translations[1].Y, 3);
        Assert.True(_actions.SetTime("", 9f));
        Assert.False(_actions.SetTime("other", 0f));
        Assert.False(_actions.SetTime("", float.NaN));
        _ = X();
        Assert.Equal(5f, _pose.Translations[1].Y, 3);
        Assert.Empty(Ended());

        _actions.Play("Still", speed: 0f); // a clip of one pose
        Assert.Equal([7f, 7f], Xs(2));
    }

    [Fact]
    public void WhatIsNotThereEndsAtOnceAndSaysWhy()
    {
        _actions.Play("Nothing");
        Assert.Equal(0f, X());
        _actions.Play("Ten", mask: "Tail");
        Assert.Equal(0f, X());
        List<ActionEnd> ended = Ended();
        Assert.Equal([("Nothing", false), ("Ten", false)], ended.Select(static end => (end.Clip, end.Finished)));
        Assert.Contains("no clip", ended[0].Problem, StringComparison.Ordinal);
        Assert.Contains("'Tail'", ended[1].Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherBodyIsFollowedOrItEnds()
    {
        var small = new SkinData("Small", [s_skin.Joints[0]]);
        _actions.Play("Ten");
        _ = X();
        AnimationPose pose = AnimationPose.FromRestPose(small);
        _actions.Advance(small, [new("Ten", 1f, [Moves(0, new Vector3(1, 0, 0), new Vector3(1, 0, 0))])], null, Step);
        _actions.ShowOthers([], pose, 0, rootMotion: false);
        Assert.Equal((1f, 0.2f), (pose.Translations[0].X, MathF.Round(_actions.TimeIn(), 3)));
        _actions.Advance(small, [], null, Step);
        Assert.Equal("Ten", Assert.Single(Ended()).Clip);
    }

    private AnimationGraphInstance Graph(params (string Name, string Value)[] slot)
    {
        GraphNode[] nodes = [TestGraphs.Node("c", "clip.sample", ("clip", "Walk")), TestGraphs.Node("s", AnimationGraphRegistry.Slot, slot)];
        AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(TestGraphs.Of(nodes, [new GraphLink("c", "out", "s", "in"), new GraphLink("s", "out", "o", "in")]));
        Assert.True(result.Success, string.Join(" ", result.Diagnostics));
        return new AnimationGraphInstance(result.Graph!) { Actions = _actions };
    }

    private Vector3 Evaluate(AnimationGraphInstance graph, int joint)
    {
        _actions.Advance(s_skin, s_clips, null, Step);
        graph.Evaluate(s_skin, s_clips, Step, _pose);
        return _pose.Translations[joint];
    }

    [Fact]
    public void AGraphShowsASlotWhereItsNodeIsAndAsItSays()
    {
        AnimationGraphInstance graph = Graph(("slot", "upper"), ("mask", "Arm"));
        Assert.True(graph.HasSlot("upper"));
        Assert.False(graph.HasSlot(""));
        _actions.Play("Ten", slot: "upper");
        Assert.Equal(0.2f, Evaluate(graph, 0).X, 3); // the walk
        Assert.Equal((10f, 10f), (_pose.Translations[1].X, _pose.Translations[2].X));
        _actions.Play("Twenty", slot: "upper", mask: "Hand"); // its own part before that of the node
        _ = Evaluate(graph, 0);
        Assert.Equal((0f, 20f), (_pose.Translations[1].X, _pose.Translations[2].X));
        _actions.Play("Ten"); // the slot that the graph has no node for is over everything
        Assert.Equal(10f, Evaluate(graph, 0).X, 3);
    }

    [Theory]
    [InlineData("start", 0.4f)]
    [InlineData("rest", 3.4f)]
    public void ASlotAddsItsActions(string from, float expected)
    {
        AnimationGraphInstance graph = Graph(("slot", ""), ("mode", "add"), ("from", from));
        Assert.True(graph.HasSlot(""));
        _actions.Play("Rise");
        _ = Evaluate(graph, 1);
        Assert.Equal(expected, Evaluate(graph, 1).Y, 3);
        Assert.Equal(0.4f, _pose.Translations[0].X, 3);
    }

    [Fact]
    public void WhatAnActionMovesTheRootByIsRootMotion()
    {
        AnimationGraphInstance graph = Graph(("slot", "other"));
        graph.RootMotion = true;
        _ = Evaluate(graph, 0);
        Assert.Equal(0.2f, graph.LastRootMotionDelta.X, 3);
        _actions.Play("Dash", fade: 0.2f);
        _ = Evaluate(graph, 0);
        Assert.Equal(0.6f, graph.LastRootMotionDelta.X, 3); // half of each
        Assert.Equal(0f, Evaluate(graph, 0).X, 3);
        Assert.Equal(1f, graph.LastRootMotionDelta.X, 3);
        _actions.Play("Rise", fade: 0f, mask: "Arm");
        _ = Evaluate(graph, 0);
        Assert.Equal(0.2f, graph.LastRootMotionDelta.X, 3);
    }

    [Fact]
    public void ActionsMakeNoGarbage()
    {
        AnimationGraphInstance graph = Graph(("slot", "arm"), ("mode", "add"), ("space", "character"));
        _actions.Play("Ten", slot: "arm", speed: 0.01f);
        _actions.Play("Twenty", speed: 0.01f, mask: "Arm");
        _ = Evaluate(graph, 0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            _ = Evaluate(graph, 0);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
