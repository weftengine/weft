using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>What an animation graph (<c>.wagh</c>) has and a visual shader has not: parameters, graphs inside nodes, transitions and events. Reading, writing, the limits, damaged files, moves of what an inner graph names.</summary>
public class AnimationGraphDocumentTests
{
    private const string Hero = """
        <AnimationGraph version="2" uid="uid://4k2m9x7q1w3ze">
          <Parameter name="speed" type="number" value="1.5"/>
          <Parameter name="how many" type="integer"/>
          <Parameter name="armed" type="boolean" value="true"/>
          <Parameter name="jump" type="trigger"/>
          <Node id="m" type="state.machine" x="0" y="0">
            <Pin name="out" direction="out" type="pose"/>
            <Property name="default" value="idle"/>
            <Graph>
              <Node id="idle" type="state" x="10" y="20">
                <Property name="name" value="Standing still"/>
                <Ref name="clip" ref="res://anims/walk.glb#Idle"/>
                <Event at="enter" name="rested"/>
                <Event at="0.25" name="blink"/>
                <Event at="leave" name="go"/>
              </Node>
              <Node id="move" type="state" x="200" y="20">
                <Graph>
                  <Node id="walk" type="clip.sample" x="0" y="0">
                    <Pin name="out" direction="out" type="pose"/>
                    <Ref name="clip" ref="res://anims/walk.glb#Walk"/>
                  </Node>
                  <Node id="o" type="output.pose" x="100" y="0">
                    <Pin name="in" direction="in" type="pose"/>
                  </Node>
                  <Link from="walk" fromPin="out" to="o" toPin="in"/>
                </Graph>
              </Node>
              <Node id="any" type="state.any" x="0" y="200"/>
              <Transition from="idle" to="move" duration="0.25" curve="smooth" interrupt="both" sync="true">
                <Condition parameter="speed" is="greaterOrEqual" value="0.1"/>
                <Condition parameter="armed" value="false"/>
              </Transition>
              <Transition from="any" to="idle" duration="0.2" exit="1" interrupt="none">
                <Condition parameter="jump"/>
              </Transition>
              <Comment x="0" y="0" width="10" height="10" text="note"/>
              <Group title="ground" x="0" y="0" width="300" height="100"/>
            </Graph>
          </Node>
          <Node id="out" type="output.pose" x="400" y="0">
            <Pin name="in" direction="in" type="pose"/>
          </Node>
          <Link from="m" fromPin="out" to="out" toPin="in"/>
        </AnimationGraph>
        """;

    private static GraphDocument Parse(string xml) => GraphDocument.Parse(xml, "hero.wagh", AssetFormats.AnimationGraph);

    private static string Refusal(string body) => Assert.Throws<ContentException>(() => Parse($"<AnimationGraph version=\"2\">{body}</AnimationGraph>")).Message;

    private static string InMachine(string body) => $"<Node id=\"m\" type=\"state.machine\"><Graph><Node id=\"a\" type=\"state\"/><Node id=\"b\" type=\"state\"/>{body}</Graph></Node>";

    [Fact]
    public void EverythingOfAnAnimationGraphIsRead()
    {
        GraphDocument graph = Parse(Hero);

        Assert.Equal(2, graph.Version);
        Assert.Equal(
            [new("speed", GraphParameterType.Number, "1.5"), new("how many", GraphParameterType.Integer), new("armed", GraphParameterType.Boolean, "true"), new("jump", GraphParameterType.Trigger)],
            graph.Parameters);
        Assert.Equal(GraphParameterType.Trigger, graph.FindParameter("jump")!.Type);
        Assert.Null(graph.FindParameter("Jump"));

        GraphDocument machine = graph.FindNode("m")!.Inner!;
        Assert.Equal(AssetFormats.AnimationGraph, machine.Format);
        GraphNode idle = machine.FindNode("idle")!;
        Assert.Equal([new("rested", GraphEventMoment.Enter), new("blink", GraphEventMoment.Time, 0.25f), new("go", GraphEventMoment.Leave)], idle.Events);
        Assert.Equal("res://anims/walk.glb#Idle", idle.FindProperty("clip")!.Ref.Path);
        Assert.Null(idle.Inner);
        Assert.Equal(["walk", "o"], machine.FindNode("move")!.Inner!.Nodes.Select(n => n.Id));
        Assert.Single(machine.FindNode("move")!.Inner!.Links);

        Assert.Equal(2, machine.Transitions.Count);
        GraphTransition go = machine.Transitions[0];
        Assert.Equal(("idle", "move", 0.25f, TransitionCurve.Smooth, null, TransitionInterrupt.Both, true), (go.From, go.To, go.Duration, go.Curve, go.Exit, go.Interrupt, go.Sync));
        Assert.Equal([new GraphCondition("speed", TransitionCompare.GreaterOrEqual, "0.1"), new GraphCondition("armed", TransitionCompare.Equal, "false")], go.Conditions);
        GraphTransition back = machine.Transitions[1];
        Assert.Equal((1f, TransitionInterrupt.None, false, TransitionCurve.Linear), (back.Exit, back.Interrupt, back.Sync, back.Curve));
        Assert.Equal([new GraphCondition("jump")], back.Conditions);
        Assert.Equal("note", machine.Comments.Single().Text);
        Assert.Equal("ground", machine.Groups.Single().Title);
        graph.Validate();
    }

    [Fact]
    public void WhatIsReadIsWrittenAsItWas() => Assert.Equal(Hero.ReplaceLineEndings("\n") + "\n", Parse(Hero).ToXml().ReplaceLineEndings("\n"));

    [Fact]
    public void AnOlderFileIsRefused() =>
        Assert.Contains("hero.wagh is version 1", Assert.Throws<ContentException>(() => Parse("<AnimationGraph version=\"1\"/>")).Message, StringComparison.Ordinal);

    [Fact]
    public void ATransitionThatSaysNothingHasTheUsualValues()
    {
        GraphTransition transition = Parse($"<AnimationGraph version=\"2\">{InMachine("<Transition from=\"a\" to=\"b\"/>")}</AnimationGraph>").Nodes[0].Inner!.Transitions.Single();

        Assert.Equal(new GraphTransition("a", "b") { Conditions = transition.Conditions }, transition);
        Assert.Equal((0.2f, TransitionInterrupt.Target), (transition.Duration, transition.Interrupt));
    }

    [Fact]
    public void CookedItReadsBackTheSame()
    {
        GraphDocument cooked = GraphDocument.Parse(XmlBinary.Write(Parse(Hero).ToNode()), "hero.wagh", AssetFormats.AnimationGraph);

        Assert.Equal(Parse(Hero).ToXml(), cooked.ToXml());
    }

    [Fact]
    public void AVisualShaderHasNoneOfIt()
    {
        foreach (string body in new[] { "<Parameter name=\"a\" type=\"number\"/>", "<Transition from=\"a\" to=\"a\"/>", "<Node id=\"n\" type=\"t\"><Graph/></Node>", "<Node id=\"n\" type=\"t\"><Event at=\"1\" name=\"e\"/></Node>" })
        {
            Assert.Throws<ContentException>(() => GraphDocument.Parse($"<VisualShader version=\"1\"><Node id=\"a\" type=\"t\"/>{body}</VisualShader>", "g.vshd", AssetFormats.VisualShader));
        }

        var shader = new GraphDocument { Format = AssetFormats.VisualShader };
        Assert.Throws<ContentException>((shader with { Parameters = [new("a", GraphParameterType.Number)] }).Validate);
        Assert.Throws<ContentException>((shader with { Nodes = [new GraphNode("n", "t") { Inner = shader }] }).Validate);
        Assert.Throws<ContentException>((shader with { Nodes = [new GraphNode("n", "t") { Events = [new("e", GraphEventMoment.Enter)] }] }).Validate);
        Assert.Contains("up to 1", Assert.Throws<ContentException>(() => GraphDocument.Parse("<VisualShader version=\"2\"/>", "g.vshd", AssetFormats.VisualShader)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<Parameter type=\"number\"/>", "name")]
    [InlineData("<Parameter name=\"\" type=\"number\"/>", "name")]
    [InlineData("<Parameter name=\"a\"/>", "type")]
    [InlineData("<Parameter name=\"a\" type=\"colour\"/>", "colour")]
    [InlineData("<Parameter name=\"a\" type=\"number\"/><Parameter name=\"a\" type=\"trigger\"/>", "'a' is there twice")]
    [InlineData("<Transition from=\"a\" to=\"a\"/>", "'a', which does not exist")]
    [InlineData("<Node id=\"n\" type=\"t\"><Graph><Parameter name=\"a\" type=\"number\"/></Graph></Node>", "Parameter")]
    [InlineData("<Node id=\"n\" type=\"t\"><Graph/><Graph/></Node>", "Graph")]
    [InlineData("<Node id=\"n\" type=\"t\"><Graph><Node id=\"x\" type=\"t\"/><Node id=\"x\" type=\"t\"/></Graph></Node>", "'x' is used twice")]
    [InlineData("<Node id=\"n\" type=\"t\"><Event at=\"soon\" name=\"e\"/></Node>", "soon")]
    [InlineData("<Node id=\"n\" type=\"t\"><Event at=\"-1\" name=\"e\"/></Node>", "-1")]
    [InlineData("<Node id=\"n\" type=\"t\"><Event at=\"5000\" name=\"e\"/></Node>", "5000")]
    [InlineData("<Node id=\"n\" type=\"t\"><Event name=\"e\"/></Node>", "at")]
    public void AFaultIsNamed(string body, string mention) => Assert.Contains(mention, Refusal(body), StringComparison.Ordinal);

    [Theory]
    [InlineData("<Transition from=\"a\" to=\"c\"/>", "'c', which does not exist")]
    [InlineData("<Transition from=\"a\"/>", "to")]
    [InlineData("<Transition from=\"a\" to=\"b\" duration=\"-1\"/>", "duration")]
    [InlineData("<Transition from=\"a\" to=\"b\" duration=\"NaN\"/>", "duration")]
    [InlineData("<Transition from=\"a\" to=\"b\" exit=\"4000\"/>", "exit")]
    [InlineData("<Transition from=\"a\" to=\"b\" curve=\"wavy\"/>", "wavy")]
    [InlineData("<Transition from=\"a\" to=\"b\" interrupt=\"maybe\"/>", "maybe")]
    [InlineData("<Transition from=\"a\" to=\"b\" sync=\"maybe\"/>", "maybe")]
    [InlineData("<Transition from=\"a\" to=\"b\"><Condition/></Transition>", "parameter")]
    [InlineData("<Transition from=\"a\" to=\"b\"><Condition parameter=\"p\" is=\"near\"/></Transition>", "near")]
    [InlineData("<Transition from=\"a\" to=\"b\"><Condition parameter=\"p\" value=\"\"/></Transition>", "value")]
    public void AFaultOfATransitionIsNamed(string transition, string mention) => Assert.Contains(mention, Refusal(InMachine(transition)), StringComparison.Ordinal);

    [Fact]
    public void TheLineOfAFaultInAnInnerGraphIsSaid() =>
        Assert.Contains("hero.wagh (line 3)", Refusal("\n<Node id=\"n\" type=\"t\"><Graph>\n<Link from=\"x\" fromPin=\"o\" to=\"y\" toPin=\"i\"/></Graph></Node>"), StringComparison.Ordinal);

    [Fact]
    public void GraphsAreInsideNodesUpToADepth()
    {
        static string Nested(int depth) => string.Concat(Enumerable.Repeat("<Node id=\"n\" type=\"t\"><Graph>", depth)) + string.Concat(Enumerable.Repeat("</Graph></Node>", depth));

        GraphDocument deepest = Parse($"<AnimationGraph>{Nested(GraphDocument.MaxDepth)}</AnimationGraph>");
        Assert.Equal(deepest.ToXml(), Parse(deepest.ToXml()).ToXml());
        Assert.Contains("deep", Refusal(Nested(GraphDocument.MaxDepth + 1)), StringComparison.Ordinal);

        GraphDocument built = new() { Format = AssetFormats.AnimationGraph };
        for (int i = 0; i <= GraphDocument.MaxDepth; i++)
        {
            built = new GraphDocument { Format = AssetFormats.AnimationGraph, Nodes = [new GraphNode("n", "t") { Inner = built }] };
        }

        Assert.Throws<ContentException>(built.Validate);
    }

    [Fact]
    public void TheLimitsCountEveryLevelTogether()
    {
        var full = new GraphDocument { Format = AssetFormats.AnimationGraph, Nodes = [.. Enumerable.Range(0, GraphDocument.MaxNodes / 2).Select(i => new GraphNode($"n{i}", "t"))] };
        var graph = new GraphDocument { Format = AssetFormats.AnimationGraph, Nodes = [new GraphNode("a", "t") { Inner = full }, new GraphNode("b", "t") { Inner = full with { Nodes = [.. full.Nodes.Skip(2)] } }] };
        graph.Validate();

        Assert.Contains("nodes", Assert.Throws<ContentException>((graph with { Nodes = [graph.Nodes[0], new GraphNode("b", "t") { Inner = full }] }).Validate).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARandomlyChangedFileIsAContentErrorOrAGraphThatValidates()
    {
        byte[] whole = Encoding.UTF8.GetBytes(Hero);
        var random = new Random(4242);
        int read = 0;
        for (int i = 0; i < 1500; i++)
        {
            byte[] bytes = [.. whole];
            for (int changes = random.Next(1, 4); changes > 0; changes--)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(32, 127);
            }

            Exception? error = Record.Exception(() =>
            {
                GraphDocument graph = GraphDocument.Parse(bytes, "hero.wagh", AssetFormats.AnimationGraph);
                graph.Validate();
                Assert.Equal(graph.ToXml(), Parse(graph.ToXml()).ToXml());
                read++;
            });
            Assert.True(error is null or ContentException, $"change {i}: {error}");
        }

        Assert.True(read > 20, "the changes have to leave some files that read");
    }

    private sealed class ModelStandIn : IAssetImporter
    {
        public string Name => "file";

        public IReadOnlyList<string> Extensions { get; } = [".glb"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(context.Bytes.ToArray(), ".up");
    }

    [Fact]
    public void MovingAFileRewritesTheClipsThatStatesAndWhatIsInThemName()
    {
        using var folder = new TempFolder();
        folder.Write("anims/walk.glb", "walk");
        folder.Write("hero.wagh", Hero);
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));
        new AssetImporter(files, [new ModelStandIn()]).Run();

        Assert.True(new AssetDatabase(files).Move("res://anims/walk.glb", "res://people/stroll.glb").Applied);

        GraphDocument machine = GraphDocument.Load(files, "res://hero.wagh").FindNode("m")!.Inner!;
        Assert.Equal("res://people/stroll.glb#Idle", machine.FindNode("idle")!.FindProperty("clip")!.Ref.Path);
        Assert.Equal("res://people/stroll.glb#Walk", machine.FindNode("move")!.Inner!.FindNode("walk")!.FindProperty("clip")!.Ref.Path);
    }
}
