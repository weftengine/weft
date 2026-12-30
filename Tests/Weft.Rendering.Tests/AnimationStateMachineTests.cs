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

/// <summary>What state machines and blends of a version 2 animation graph do over time: typed parameters, conditions, exit times, curves, interruption, events, graphs inside states.</summary>
public class AnimationStateMachineTests
{
    private const float Step = 0.1f;

    // One joint; each clip holds it at its own place, or moves it, so that a pose says which clips are in it and how much of each.
    private static readonly SkinData s_skin = new("rig", [new SkeletonJoint("root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)]);

    private static AnimationClipData Moves(string name, float duration, Vector3 from, Vector3 to) =>
        new(name, duration, [new AnimationChannelData(0, "root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, duration], [from.X, from.Y, from.Z, to.X, to.Y, to.Z], 3)]);

    private static readonly AnimationClipData[] s_clips =
    [
        Moves("A", 1f, Vector3.Zero, Vector3.Zero),
        Moves("B", 1f, new(1, 0, 0), new(1, 0, 0)),
        Moves("C", 1f, new(0, 1, 0), new(0, 1, 0)),
        Moves("Climb", 1f, Vector3.Zero, new(0, 0, 1)),
        Moves("Slow", 2f, Vector3.Zero, new(0, 0, 1)),
    ];

    private sealed class Player
    {
        private readonly AnimationPose _pose = AnimationPose.FromRestPose(s_skin);

        public Player(string parameters, string machine, string more = "")
        {
            string xml = $"""
                <AnimationGraph version="2">{parameters}
                  <Node id="m" type="state.machine"><Pin name="out" direction="out" type="pose"/><Property name="default" value="a"/><Graph>{machine}</Graph></Node>{more}
                  <Node id="o" type="output.pose"><Pin name="in" direction="in" type="pose"/></Node>
                  <Link from="m" fromPin="out" to="o" toPin="in"/>
                </AnimationGraph>
                """;
            AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(GraphDocument.Parse(xml, "test.wagh", AssetFormats.AnimationGraph));
            Assert.True(result.Success, string.Join(" ", result.Diagnostics));
            Graph = new AnimationGraphInstance(result.Graph!);
        }

        public AnimationGraphInstance Graph { get; }

        public List<string> Events { get; } = [];

        public Vector3 Run(int steps = 1, float step = Step)
        {
            for (int i = 0; i < steps; i++)
            {
                Graph.Evaluate(s_skin, s_clips, step, _pose, Events.Add);
            }

            Vector3 at = _pose.Translations[0];
            return new Vector3(MathF.Round(at.X, 3), MathF.Round(at.Y, 3), MathF.Round(at.Z, 3)) + Vector3.Zero;
        }
    }

    private static string State(string id, string clip, string more = "", string inside = "") => $"<Node id=\"{id}\" type=\"state\"><Property name=\"clip\" value=\"{clip}\"/>{more}{inside}</Node>";

    private static string Goes(string from, string to, string attributes = "duration=\"0\"", params string[] conditions) =>
        $"<Transition from=\"{from}\" to=\"{to}\" {attributes}>{string.Concat(conditions.Select(c => $"<Condition {c}/>"))}</Transition>";

    private static readonly string s_three = State("a", "A") + State("b", "B") + State("c", "C");

    [Fact]
    public void AllTheConditionsOfATransitionHaveToHold()
    {
        var player = new Player(
            "<Parameter name=\"speed\" type=\"number\" value=\"5\"/><Parameter name=\"ammo\" type=\"integer\"/><Parameter name=\"armed\" type=\"boolean\"/>",
            s_three + Goes("a", "b", "duration=\"0\"", "parameter=\"speed\" is=\"greater\" value=\"1\"", "parameter=\"ammo\" is=\"greaterOrEqual\" value=\"2\"", "parameter=\"armed\"") + Goes("b", "a", "duration=\"0\"", "parameter=\"armed\" value=\"false\""));
        Assert.Equal(Vector3.Zero, player.Run());
        player.Graph.SetParam("armed", 1f);
        Assert.Equal(Vector3.Zero, player.Run());
        player.Graph.SetParam("ammo", 1.6f);
        Assert.Equal(2f, player.Graph.GetParam("ammo"));      // a whole number
        Assert.Equal(Vector3.UnitX, player.Run());
        player.Graph.SetParam("armed", 0f);
        Assert.Equal(Vector3.Zero, player.Run());
    }

    [Fact]
    public void WhatAMachineIsDoingIsSaid()
    {
        var player = new Player("<Parameter name=\"go\" type=\"boolean\"/>", State("a", "Climb") + State("b", "B") + Goes("b", "a", "duration=\"0\"", "parameter=\"go\" value=\"false\"") + Goes("a", "b", "duration=\"0.4\"", "parameter=\"go\""));
        Assert.Null(player.Graph.StatusOf());                 // nothing has played
        player.Run(3);
        Assert.Null(player.Graph.StatusOf("nothing"));
        StateMachineStatus status = player.Graph.StatusOf("m")!.Value;
        Assert.Equal(("a", -1, null, 1f), (status.State.Id, status.Transition, status.Leaving, status.Shows));
        Assert.Equal(0.3f, status.Played, 3);

        player.Graph.SetParam("go", 1f);
        player.Run();
        status = player.Graph.StatusOf()!.Value;
        Assert.Equal(("b", 1, "a"), (status.State.Id, status.Transition, status.Leaving!.Id));
        Assert.Equal(0.25f, status.Shows, 3);
        player.Run(3);
        status = player.Graph.StatusOf()!.Value;
        Assert.Equal((-1, null, 1f), (status.Transition, status.Leaving, status.Shows));
    }

    [Fact]
    public void AGraphThatIsReadAgainGoesOnFromWhereItWas()
    {
        const string Go = "<Parameter name=\"go\" type=\"boolean\"/>";
        string goes = Goes("a", "b", "duration=\"0\"", "parameter=\"go\"");
        var player = new Player(Go, State("a", "A") + State("b", "Climb") + goes);
        player.Graph.SetParam("go", 1f);
        Assert.Equal(new Vector3(0, 0, 0.5f), player.Run(5));

        // Another state before it: what counts is the id of the node.
        CompiledAnimationGraph changed = new Player(Go, State("c", "C") + State("a", "A") + State("b", "Climb") + goes).Graph.Graph;
        var pose = AnimationPose.FromRestPose(s_skin);
        var after = new AnimationGraphInstance(changed, null, player.Graph);
        after.Evaluate(s_skin, s_clips, 0.1f, pose);
        Assert.Equal(1f, after.GetParam("go"));
        Assert.Equal("b", after.StatusOf()!.Value.State.Id);
        Assert.Equal(0.6f, pose.Translations[0].Z, 3);

        // The state it was in is gone: it begins again.
        after = new AnimationGraphInstance(new Player(Go, s_three.Replace("\"b\"", "\"d\"", StringComparison.Ordinal)).Graph.Graph, null, player.Graph);
        after.Evaluate(s_skin, s_clips, 0.1f, pose);
        Assert.Equal("a", after.StatusOf()!.Value.State.Id);
    }

    [Fact]
    public void ATriggerIsUsedOnce()
    {
        var player = new Player("<Parameter name=\"hit\" type=\"trigger\"/><Parameter name=\"far\" type=\"boolean\"/>",
            s_three + Goes("a", "b", "duration=\"0\"", "parameter=\"hit\"") + Goes("b", "c", "duration=\"0\"", "parameter=\"hit\"", "parameter=\"far\"") + Goes("b", "a", "duration=\"0\"", "parameter=\"hit\""));
        player.Graph.SetParam("hit", 1f);
        Assert.Equal(1f, player.Graph.GetParam("hit"));
        Assert.Equal(Vector3.UnitX, player.Run());
        Assert.Equal(0f, player.Graph.GetParam("hit"));
        Assert.Equal(Vector3.UnitX, player.Run(5));
        player.Graph.SetParam("hit", 1f);
        player.Graph.SetParam("far", 1f);
        Assert.Equal(Vector3.UnitY, player.Run());            // the first in the file that can
        player.Graph.SetParam("hit", 1f);
        Assert.Equal(Vector3.UnitY, player.Run(3));
        Assert.Equal(1f, player.Graph.GetParam("hit"));       // nothing used it: it waits
        player.Graph.SetParam("hit", 0f);
        Assert.Equal(0f, player.Graph.GetParam("hit"));
    }

    [Theory]
    [InlineData("exit=\"0.5\"", 5)]
    [InlineData("exit=\"1\"", 10)]
    [InlineData("exit=\"2.5\"", 25)]
    public void ATransitionWaitsUntilSoMuchOfTheStateHasPlayed(string exit, int steps)
    {
        var player = new Player("", s_three + Goes("a", "b", "duration=\"0\" " + exit));
        Assert.Equal(Vector3.Zero, player.Run(steps));
        Assert.Equal(Vector3.UnitX, player.Run());
    }

    [Fact]
    public void AClipThatDoesNotLoopHasPlayedAtItsEnd()
    {
        var player = new Player("", State("a", "Climb", "<Property name=\"loop\" value=\"false\"/>") + State("b", "B") + Goes("a", "b", "duration=\"0\" exit=\"1\""));
        Assert.Equal(new Vector3(0, 0, 1), player.Run(10));
        Assert.Equal(Vector3.UnitX, player.Run());

        // Backwards it goes from the end to the start, and has played there.
        player = new Player("", State("a", "Climb", "<Property name=\"loop\" value=\"false\"/><Property name=\"speed\" value=\"-1\"/>") + State("b", "B") + Goes("a", "b", "duration=\"0\" exit=\"1\""));
        Assert.Equal(new Vector3(0, 0, 0.7f), player.Run(3));
        Assert.Equal(Vector3.Zero, player.Run(7));
        Assert.Equal(Vector3.UnitX, player.Run());
    }

    [Fact]
    public void AStateBeginsAtItsOffset()
    {
        var player = new Player("", State("a", "Slow", "<Property name=\"offset\" value=\"0.25\"/>") + State("b", "B") + Goes("a", "b", "duration=\"0\" exit=\"1\""));
        Assert.Equal(new Vector3(0, 0, 0.3f), player.Run());
        Assert.Equal(new Vector3(0, 0, 0.95f), player.Run(13));
    }

    [Theory]
    [InlineData("linear", 0.25f, 0.5f, 0.75f)]
    [InlineData("smooth", 0.156f, 0.5f, 0.844f)]
    [InlineData("easeIn", 0.062f, 0.25f, 0.562f)]
    [InlineData("easeOut", 0.438f, 0.75f, 0.938f)]
    public void ATransitionFollowsItsCurve(string curve, float first, float second, float third)
    {
        var player = new Player("<Parameter name=\"go\" type=\"boolean\" value=\"true\"/>", s_three + Goes("a", "b", $"duration=\"0.4\" curve=\"{curve}\"", "parameter=\"go\""));
        Assert.Equal([first, second, third, 1f, 1f], new[] { player.Run().X, player.Run().X, player.Run().X, player.Run().X, player.Run().X });
    }

    [Theory]
    [InlineData("target", "b", true)]
    [InlineData("target", "a", false)]
    [InlineData("target", "any", true)]
    [InlineData("source", "b", false)]
    [InlineData("source", "a", true)]
    [InlineData("both", "b", true)]
    [InlineData("both", "a", true)]
    [InlineData("none", "b", false)]
    [InlineData("none", "a", false)]
    [InlineData("none", "any", false)]
    public void ATransitionIsInterruptedByThoseItLets(string interrupt, string from, bool interrupted)
    {
        var player = new Player("<Parameter name=\"go\" type=\"boolean\" value=\"true\"/><Parameter name=\"hit\" type=\"trigger\"/>",
            s_three + "<Node id=\"any\" type=\"state.any\"/>" + Goes(from, "c", "duration=\"0.4\"", "parameter=\"hit\"") + Goes("a", "b", $"duration=\"0.4\" interrupt=\"{interrupt}\"", "parameter=\"go\""));
        Assert.Equal(new Vector3(0.5f, 0, 0), player.Run(2));
        player.Graph.SetParam("hit", 1f);

        // It goes on from the pose it had, which stays as it was.
        Assert.Equal(interrupted ? new Vector3(0.375f, 0.25f, 0) : new Vector3(0.75f, 0, 0), player.Run());
        Vector3 end = player.Run(8);
        Assert.Equal(interrupted || from != "a" ? Vector3.UnitY : Vector3.UnitX, end);
    }

    [Fact]
    public void AnInterruptedTransitionCanBeInterruptedAgain()
    {
        var player = new Player("<Parameter name=\"to\" type=\"integer\"/>",
            s_three + "<Node id=\"any\" type=\"state.any\"/>" + string.Concat("abc".Select((state, i) => Goes("any", state.ToString(), "duration=\"0.4\"", $"parameter=\"to\" value=\"{i}\""))));
        Vector3 before = player.Run();
        var random = new Random(5);
        for (int i = 0; i < 200; i++)
        {
            player.Graph.SetParam("to", random.Next(3));
            Vector3 now = player.Run(1, 0.02f);
            Assert.True(Vector3.Distance(before, now) < 0.15f, $"step {i}: {before} to {now}");
            before = now;
        }
    }

    [Fact]
    public void AStateCanBeEnteredAgain()
    {
        var player = new Player("<Parameter name=\"again\" type=\"trigger\"/>", State("a", "Climb", inside: "<Event at=\"enter\" name=\"in\"/><Event at=\"leave\" name=\"out\"/>") + Goes("a", "a", "duration=\"0.2\"", "parameter=\"again\""));
        Assert.Equal(new Vector3(0, 0, 0.5f), player.Run(5));
        player.Graph.SetParam("again", 1f);
        Assert.Equal(new Vector3(0, 0, 0.3f), player.Run());  // half of what it had, half of the first step
        Assert.Equal(new Vector3(0, 0, 0.2f), player.Run());
        Assert.Equal(["in", "out", "in"], player.Events);
    }

    [Fact]
    public void ScriptsAreToldWhenAStateIsEnteredAndLeft()
    {
        var player = new Player("<Parameter name=\"go\" type=\"boolean\"/>",
            State("a", "A", inside: "<Event at=\"enter\" name=\"a in\"/><Event at=\"leave\" name=\"a out\"/>") + State("b", "B", inside: "<Event at=\"enter\" name=\"b in\"/><Event at=\"0\" name=\"b starts\"/><Event at=\"0.25\" name=\"b quarter\"/>")
            + Goes("a", "b", "duration=\"0.3\"", "parameter=\"go\""));
        player.Run(3);
        Assert.Equal(["a in"], player.Events);
        player.Graph.SetParam("go", 1f);
        player.Run(3);
        Assert.Equal(["a in", "a out", "b in", "b starts", "b quarter"], player.Events);
    }

    private const string Mix = """
        <Graph>
          <Node id="b" type="clip.sample"><Pin name="out" direction="out"/><Property name="clip" value="B"/><Event at="0.05" name="b step"/></Node>
          <Node id="climb" type="clip.sample"><Pin name="out" direction="out"/><Property name="clip" value="Climb"/><Event at="0.05" name="climb step"/></Node>
          <Node id="mix" type="blend.lerp"><Pin name="a" direction="in"/><Pin name="b" direction="in"/><Pin name="out" direction="out"/><Property name="param" value="mix"/></Node>
          <Node id="o" type="output.pose"><Pin name="in" direction="in"/></Node>
          <Link from="b" fromPin="out" to="mix" toPin="a"/><Link from="climb" fromPin="out" to="mix" toPin="b"/><Link from="mix" fromPin="out" to="o" toPin="in"/>
        </Graph>
        """;

    [Fact]
    public void AStateCanPlayABlend()
    {
        var player = new Player("<Parameter name=\"go\" type=\"boolean\"/><Parameter name=\"mix\" type=\"number\" value=\"0.25\"/>",
            State("a", "A") + $"<Node id=\"b\" type=\"state\"><Property name=\"speed\" value=\"2\"/>{Mix}</Node>" + Goes("a", "b", "duration=\"0\"", "parameter=\"go\"") + Goes("b", "a", "duration=\"0\"", "parameter=\"go\" value=\"false\""));
        player.Run(4);
        player.Graph.SetParam("go", 1f);
        Assert.Equal(new Vector3(0.75f, 0, 0.05f), player.Run());         // from its start, at twice the speed
        Assert.Equal(["b step"], player.Events);                          // only the one with more weight tells
        player.Graph.SetParam("mix", 0.75f);
        Assert.Equal(new Vector3(0.25f, 0, 0.3f), player.Run());
        player.Graph.SetParam("go", 0f);
        Assert.Equal(Vector3.Zero, player.Run());
        player.Graph.SetParam("go", 1f);
        Assert.Equal(new Vector3(0.25f, 0, 0.15f), player.Run());         // from its start again
        Assert.Equal(["b step", "climb step"], player.Events);
    }

    [Fact]
    public void AStateCanHoldAnotherMachineThatBeginsAgainWhenItIsEntered()
    {
        string inner = $"<Node id=\"b\" type=\"state\"><Graph><Node id=\"n\" type=\"state.machine\"><Pin name=\"out\" direction=\"out\"/><Graph>{State("one", "B")}{State("two", "C")}{Goes("one", "two", "duration=\"0\" exit=\"0.3\"")}</Graph></Node>"
            + "<Node id=\"o\" type=\"output.pose\"><Pin name=\"in\" direction=\"in\"/></Node><Link from=\"n\" fromPin=\"out\" to=\"o\" toPin=\"in\"/></Graph></Node>";
        var player = new Player("<Parameter name=\"go\" type=\"boolean\"/>", State("a", "A") + inner + Goes("a", "b", "duration=\"0\"", "parameter=\"go\"") + Goes("b", "a", "duration=\"0\"", "parameter=\"go\" value=\"false\""));
        player.Run(9);
        for (int i = 0; i < 2; i++)
        {
            player.Graph.SetParam("go", 1f);
            Assert.Equal(Vector3.UnitX, player.Run(3));
            Assert.Equal(Vector3.UnitY, player.Run());
            player.Graph.SetParam("go", 0f);
            Assert.Equal(Vector3.Zero, player.Run());
        }
    }

    [Fact]
    public void AMachineWithoutWeightGoesOnAndKeepsItsEventsToItself()
    {
        // The machine feeds the side of a blend that does not show at first.
        string xml = $"""
            <AnimationGraph version="2"><Parameter name="show" type="boolean"/>
              <Node id="m" type="state.machine"><Pin name="out" direction="out"/><Graph>{State("a", "A", inside: "<Event at=\"leave\" name=\"left\"/>")}{State("b", "B")}{Goes("a", "b", "duration=\"0\" exit=\"0.5\"")}</Graph></Node>
              <Node id="c" type="clip.sample"><Pin name="out" direction="out"/><Property name="clip" value="C"/></Node>
              <Node id="mix" type="blend.lerp"><Pin name="a" direction="in"/><Pin name="b" direction="in"/><Pin name="out" direction="out"/><Property name="param" value="show"/></Node>
              <Node id="o" type="output.pose"><Pin name="in" direction="in"/></Node>
              <Link from="c" fromPin="out" to="mix" toPin="a"/><Link from="m" fromPin="out" to="mix" toPin="b"/><Link from="mix" fromPin="out" to="o" toPin="in"/>
            </AnimationGraph>
            """;
        var graph = new AnimationGraphInstance(AnimationGraphCompiler.Compile(GraphDocument.Parse(xml, "test.wagh", AssetFormats.AnimationGraph)).Graph!);
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        var events = new List<string>();
        for (int i = 0; i < 8; i++)
        {
            graph.Evaluate(s_skin, s_clips, Step, pose, events.Add);
            Assert.Equal(Vector3.UnitY, pose.Translations[0]);
        }

        graph.SetParam("show", 1f);
        graph.Evaluate(s_skin, s_clips, Step, pose, events.Add);
        Assert.Equal(Vector3.UnitX, pose.Translations[0]);
        Assert.Empty(events);
    }

    [Fact]
    public void AnUndeclaredParameterIsSaidToBeAndKept()
    {
        var player = new Player("<Parameter name=\"speed\" type=\"number\" value=\"3\"/>", s_three);
        Assert.Equal(3f, player.Graph.GetParam("speed"));
        Assert.True(player.Graph.SetParam("speed", 2f));
        Assert.True(player.Graph.SetParam("speed", float.NaN));
        Assert.Equal(2f, player.Graph.GetParam("speed"));
        Assert.Equal(0f, player.Graph.GetParam("sped"));
        Assert.False(player.Graph.SetParam("sped", 2f));
        Assert.Equal(2f, player.Graph.GetParam("sped"));
    }

    // A walk of a second and a run of half of one, whose steps are at the same share of them: X is how far through its stride the walk is, Z the run.
    private static readonly AnimationClipData[] s_strides = [Moves("Walk", 1f, Vector3.Zero, new(1, 0, 0)), Moves("Run", 0.5f, Vector3.Zero, new(0, 0, 1)), Moves("Still", 0f, Vector3.Zero, Vector3.Zero)];

    private static AnimationGraphInstance Strides(string blend, string walk = "", string run = "", string runClip = "Run")
    {
        string xml = $"""
            <AnimationGraph version="2"><Parameter name="speed" type="number"/>
              <Node id="w" type="clip.sample"><Pin name="out" direction="out"/><Property name="clip" value="Walk"/>{walk}</Node>
              <Node id="r" type="clip.sample"><Pin name="out" direction="out"/><Property name="clip" value="{runClip}"/>{run}</Node>
              <Node id="b" type="{blend}"><Pin name="a" direction="in"/><Pin name="b" direction="in"/><Pin name="out" direction="out"/><Property name="param" value="speed"/><Property name="thresholds" value="0,1"/><Property name="points" value="0 0, 1 0"/><Property name="sync" value="true"/></Node>
              <Node id="o" type="output.pose"><Pin name="in" direction="in"/></Node>
              <Link from="w" fromPin="out" to="b" toPin="a"/><Link from="r" fromPin="out" to="b" toPin="b"/><Link from="b" fromPin="out" to="o" toPin="in"/>
            </AnimationGraph>
            """;
        return new AnimationGraphInstance(AnimationGraphCompiler.Compile(GraphDocument.Parse(xml, "test.wagh", AssetFormats.AnimationGraph)).Graph!);
    }

    [Theory]
    [InlineData("blend.lerp")]
    [InlineData("blend.1d")]
    [InlineData("blend.2d")]
    public void AWalkAndARunThatAreBlendedKeepTheirStepsTogether(string blend)
    {
        AnimationGraphInstance graph = Strides(blend);
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        double stride = 0;
        var random = new Random(3);
        for (int i = 0; i < 300; i++)
        {
            float speed = random.NextSingle();
            graph.SetParam("speed", speed);
            graph.Evaluate(s_skin, s_strides, 0.02f, pose);
            stride += 0.02 / (1 - (speed * 0.5));              // the stride takes from a second to half of one
            float share = (float)(stride - Math.Floor(stride));
            if (share is > 0.001f and < 0.999f)
            {
                Assert.Equal(share * (1 - speed), pose.Translations[0].X, 3);
                Assert.Equal(share * speed, pose.Translations[0].Z, 3);
            }
        }
    }

    [Fact]
    public void StepsThatAreAtOtherPlacesInTheClipsAreBroughtTogetherByAnOffset()
    {
        AnimationGraphInstance graph = Strides("blend.lerp", run: "<Property name=\"offset\" value=\"0.25\"/>");
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        graph.SetParam("speed", 0.5f);
        graph.Evaluate(s_skin, s_strides, 0.75f * 0.5f, pose);
        Assert.Equal(0.25f, pose.Translations[0].X, 3);
        Assert.Equal(0.375f, pose.Translations[0].Z, 3);
    }

    [Fact]
    public void OnlyTheClipWithMoreWeightPutsItsFootDown()
    {
        AnimationGraphInstance graph = Strides("blend.lerp", "<Event at=\"0.5\" name=\"walk\"/>", "<Event at=\"0.25\" name=\"run\"/>");
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        var events = new List<string>();
        graph.SetParam("speed", 0.4f);
        for (int i = 0; i < 8; i++)
        {
            graph.Evaluate(s_skin, s_strides, Step, pose, events.Add);
        }

        graph.SetParam("speed", 0.6f);
        for (int i = 0; i < 7; i++)
        {
            graph.Evaluate(s_skin, s_strides, Step, pose, events.Add);
        }

        Assert.Equal(["walk", "run"], events);
    }

    [Fact]
    public void WhatHasNoLengthDoesNotStopABlendThatIsInStep()
    {
        AnimationGraphInstance graph = Strides("blend.lerp", runClip: "Still");
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        graph.SetParam("speed", 0.5f);
        graph.Evaluate(s_skin, s_strides, 0.5f, pose);
        Assert.Equal(0.25f, pose.Translations[0].X, 3);
        graph.SetParam("speed", 1f);
        graph.Evaluate(s_skin, s_strides, 0.5f, pose);
        Assert.Equal(Vector3.Zero, pose.Translations[0]);
    }

    [Theory]
    [InlineData("true", 0.65f)]
    [InlineData("false", 0.05f)]
    public void ATransitionInStepGoesOnWhereTheStateWas(string sync, float expected)
    {
        var player = new Player("<Parameter name=\"go\" type=\"boolean\"/>", State("a", "Climb") + State("b", "Slow") + Goes("a", "b", $"duration=\"0\" sync=\"{sync}\"", "parameter=\"go\""));
        Assert.Equal(new Vector3(0, 0, 0.6f), player.Run(16));
        player.Graph.SetParam("go", 1f);
        Assert.Equal(new Vector3(0, 0, expected), player.Run());
    }

    [Fact]
    public void ABusyMachineMakesNoGarbage()
    {
        var player = new Player("<Parameter name=\"to\" type=\"integer\"/><Parameter name=\"mix\" type=\"number\" value=\"0.5\"/>",
            State("a", "A") + $"<Node id=\"b\" type=\"state\">{Mix}</Node>" + State("c", "C") + "<Node id=\"any\" type=\"state.any\"/>" + string.Concat("abc".Select((state, i) => Goes("any", state.ToString(), "duration=\"0.4\"", $"parameter=\"to\" value=\"{i}\""))));
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        Action<string> ignore = static _ => { };
        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                player.Graph.SetParam("to", i / 3 % 3);
                player.Graph.Evaluate(s_skin, s_clips, Step, pose, ignore);
            }
        }

        Frames(100);

        // The least of a few rounds: the runtime may allocate once on the thread, and a machine that allocates does so in every round.
        long least = long.MaxValue;
        for (int round = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Frames(200);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, least);
    }
}
