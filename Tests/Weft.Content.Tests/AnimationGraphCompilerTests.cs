using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Graphs;
using Weft.Core.Assets;
using Xunit;
using Weft.Content.Assets;

namespace Weft.Content.Tests;

public class AnimationGraphCompilerTests
{
    [Fact]
    public void DefaultGraphRoundTripsAndCompiles()
    {
        GraphDocument doc = AnimationGraphRegistry.CreateDefaultGraph(AssetUid.None, "Walk");
        string xml = doc.ToXml();
        GraphDocument parsed = GraphDocument.Parse(xml, "test.wagh", AssetFormats.AnimationGraph);

        AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(parsed);
        Assert.True(result.Success);
        Assert.NotNull(result.Graph);
        Assert.Equal(2, result.Graph!.Nodes.Count);
        Assert.Equal("clip.sample", result.Graph.Nodes[0].Type);
        Assert.Equal("output.pose", result.Graph.Nodes[1].Type);
    }

    [Fact]
    public void StateMachineTransitionsAndEventsCompile()
    {
        GraphNode sm = AnimationGraphRegistry.CreateNode("n1", "state.machine", 0f, 0f);
        sm = sm with
        {
            Properties =
            [
                GraphProperty.Text("defaultState", "Idle"),
                GraphProperty.Text("states", "Idle:IdleClip:true:1;Run:RunClip:true:1.5"),
                GraphProperty.Text("transitions", "Idle->Run:speed>=1.0:0.25;Run->Idle:speed<0.5:0.2"),
                GraphProperty.Text("events", "RunClip@0.4:Footstep"),
            ],
        };
        GraphNode outNode = AnimationGraphRegistry.CreateNode("n2", "output.pose", 200f, 0f);
        var doc = new GraphDocument
        {
            Format = AssetFormats.AnimationGraph,
            Nodes = [sm, outNode],
            Links = [new GraphLink("n1", "out", "n2", "in")],
        };

        AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(doc);
        Assert.True(result.Success);
        CompiledAnimNode compiledSm = result.Graph!.Nodes[0];
        Assert.Equal(2, compiledSm.States.Count);
        Assert.Equal(2, compiledSm.Transitions.Count);
        Assert.Equal(TransitionCompare.GreaterOrEqual, compiledSm.Transitions[0].Conditions[0].Compare);
        Assert.Empty(compiledSm.States[0].Events);
        Assert.Equal([new GraphEvent("Footstep", GraphEventMoment.Time, 0.4f)], compiledSm.States[1].Events);
    }

    [Fact]
    public void RejectsWrongFormatAndMissingOutput()
    {
        var wrongFormat = new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [] };
        Assert.False(AnimationGraphCompiler.Compile(wrongFormat).Success);

        var missingOutput = new GraphDocument
        {
            Format = AssetFormats.AnimationGraph,
            Nodes = [AnimationGraphRegistry.CreateNode("n1", "clip.sample", 0f, 0f)],
        };
        Assert.False(AnimationGraphCompiler.Compile(missingOutput).Success);
    }

    private static AnimationGraphCompileResult Compile(string body) =>
        AnimationGraphCompiler.Compile(GraphDocument.Parse($"<AnimationGraph version=\"2\"><Parameter name=\"speed\" type=\"number\"/><Parameter name=\"hit\" type=\"trigger\"/>{body}</AnimationGraph>", "test.wagh", AssetFormats.AnimationGraph));

    private const string Out = "<Node id=\"o\" type=\"output.pose\"><Pin name=\"in\" direction=\"in\"/></Node>";

    private static string Machine(string inside, string first = "a") =>
        $"<Node id=\"m\" type=\"state.machine\"><Pin name=\"out\" direction=\"out\"/><Property name=\"default\" value=\"{first}\"/><Graph><Node id=\"a\" type=\"state\"><Property name=\"clip\" value=\"A\"/></Node><Node id=\"b\" type=\"state\"><Property name=\"clip\" value=\"B\"/></Node>{inside}</Graph></Node>{Out}<Link from=\"m\" fromPin=\"out\" to=\"o\" toPin=\"in\"/>";

    [Theory]
    [InlineData("<Transition from=\"a\" to=\"b\"/>", "m", 0, "would begin at once")]
    [InlineData("<Transition from=\"a\" to=\"b\" exit=\"1\"/><Transition from=\"b\" to=\"a\"><Condition parameter=\"sped\"/></Transition>", "m", 1, "'sped'")]
    [InlineData("<Transition from=\"a\" to=\"b\"><Condition parameter=\"speed\" value=\"fast\"/></Transition>", "m", 0, "'fast'")]
    [InlineData("<Transition from=\"a\" to=\"b\"><Condition parameter=\"hit\" is=\"greater\" value=\"1\"/></Transition>", "m", 0, "trigger")]
    [InlineData("<Node id=\"any\" type=\"state.any\"/><Transition from=\"a\" to=\"any\" exit=\"1\"/>", "m", 0, "not to a state")]
    [InlineData("<Node id=\"c\" type=\"state\"/>", "m/c", -1, "neither a clip nor a graph")]
    [InlineData("<Node id=\"c\" type=\"clip.sample\"/>", "m/c", -1, "holds states")]
    [InlineData("<Node id=\"c\" type=\"state\"><Property name=\"clip\" value=\"C\"/><Property name=\"speed\" value=\"fast\"/></Node>", "m/c", -1, "'fast' in speed")]
    [InlineData("<Node id=\"c\" type=\"state\"><Graph/></Node>", "m/c", -1, "missing an 'output.pose'")]
    [InlineData("<Node id=\"c\" type=\"state\"><Event at=\"1\" name=\"e\"/><Graph><Node id=\"o\" type=\"output.pose\"/></Graph></Node>", "m/c", -1, "needs a clip")]
    [InlineData("<Node id=\"c\" type=\"state\"><Graph><Node id=\"x\" type=\"state\"><Pin name=\"out\" direction=\"out\"/></Node><Node id=\"o\" type=\"output.pose\"><Pin name=\"in\" direction=\"in\"/></Node><Link from=\"x\" fromPin=\"out\" to=\"o\" toPin=\"in\"/></Graph></Node>", "m/c/x", -1, "no place here")]
    public void AProblemSaysWhereItIs(string inside, string node, int transition, string mention)
    {
        AnimationGraphCompileResult result = Compile(Machine(inside));

        AnimationGraphProblem problem = Assert.Single(result.Problems);
        Assert.Null(result.Graph);
        Assert.Equal((node, transition), (problem.Node, problem.Transition));
        Assert.Contains(mention, problem.Message, System.StringComparison.Ordinal);
        Assert.Equal($"Node '{node}': {problem.Message}", Assert.Single(result.Diagnostics));
    }

    [Fact]
    public void AMachineStartsInAStateItHas()
    {
        Assert.Equal(1, Compile(Machine("", "b")).Graph!.Nodes[0].DefaultState);
        Assert.Contains("starts in 'x'", Assert.Single(Compile(Machine("", "x")).Problems).Message, System.StringComparison.Ordinal);
    }

    [Fact]
    public void ABlendFollowsAParameterThatIsThereAndIsNoTrigger()
    {
        string Blend(string param) => $"<Node id=\"b\" type=\"blend.lerp\"><Pin name=\"out\" direction=\"out\"/><Property name=\"param\" value=\"{param}\"/></Node>{Out}<Link from=\"b\" fromPin=\"out\" to=\"o\" toPin=\"in\"/>";

        Assert.Equal(0, Compile(Blend("speed")).Graph!.Nodes[0].Parameter);
        Assert.Contains("'sped'", Assert.Single(Compile(Blend("sped")).Problems).Message, System.StringComparison.Ordinal);
        Assert.Contains("trigger", Assert.Single(Compile(Blend("hit")).Problems).Message, System.StringComparison.Ordinal);
    }

    [Fact]
    public void ALongChainOfNodesIsRefusedAndNotWalkedToTheEndOfTheStack()
    {
        string Chain(int count) => string.Concat(System.Linq.Enumerable.Range(0, count).Select(i => $"<Node id=\"n{i}\" type=\"blend.lerp\"><Pin name=\"a\" direction=\"in\"/><Pin name=\"out\" direction=\"out\"/></Node>" + (i > 0 ? $"<Link from=\"n{i - 1}\" fromPin=\"out\" to=\"n{i}\" toPin=\"a\"/>" : "")))
            + Out + $"<Link from=\"n{count - 1}\" fromPin=\"out\" to=\"o\" toPin=\"in\"/>";

        Assert.True(Compile(Chain(AnimationGraphCompiler.MaxChain)).Success);
        Assert.Contains("in a row", Compile(Chain(GraphDocument.MaxNodes - 1)).Problems[0].Message, System.StringComparison.Ordinal);
    }

    [Fact]
    public void AVersion1MachineBecomesStatesTransitionsAndParameters()
    {
        GraphNode machine = AnimationGraphRegistry.CreateNode("m", "state.machine", 0f, 0f) with
        {
            Properties =
            [
                GraphProperty.Text("defaultState", "In the air"),
                GraphProperty.Text("states", "Idle:Idle:true:1;In the air:res://anims/jump.glb#Fall:false:1.5;In.the air:res://anims/jump.glb"),
                GraphProperty.Text("transitions", "Idle->In the air:up>0.5:0.25;*->Idle:up<=0.5;Idle->Idle:up>9;Idle->Gone:gone>1"),
                GraphProperty.Text("events", "Fall@0.5:Wind;Idle@1:Breath"),
            ],
        };
        GraphNode blend = AnimationGraphRegistry.CreateNode("b", "blend.lerp", 0f, 0f) with { Properties = [GraphProperty.Text("param", "tired"), GraphProperty.Text("weight", "0.3")] };
        var old = new GraphDocument { Format = AssetFormats.AnimationGraph, Uid = new AssetUid(77), Nodes = [machine, blend] };

        GraphDocument graph = AnimationGraphUpgrade.Upgrade(old);

        Assert.Equal((2, old.Uid), (graph.Version, graph.Uid));
        Assert.Equal([new("tired", GraphParameterType.Number, "0.3"), new("up", GraphParameterType.Number), new("gone", GraphParameterType.Number)], graph.Parameters);
        GraphDocument inner = graph.Nodes[0].Inner!;
        Assert.Equal(["Idle", "In_the_air", "In.the_air", "any"], inner.Nodes.Select(n => n.Id));
        Assert.Equal("In_the_air", Assert.Single(graph.Nodes[0].Properties).Value);
        Assert.Equal("In the air", inner.Nodes[1].FindProperty("name")!.Value);
        Assert.Equal((true, "res://anims/jump.glb#Fall"), (inner.Nodes[1].FindProperty("clip")!.IsRef, inner.Nodes[1].FindProperty("clip")!.Value));
        Assert.Equal([new GraphEvent("Wind", GraphEventMoment.Time, 0.5f)], inner.Nodes[1].Events);
        Assert.Equal([new GraphEvent("Breath", GraphEventMoment.Time, 1f)], inner.Nodes[0].Events);
        Assert.Equal([("Idle", "In_the_air", 0.25f), ("any", "Idle", 0.2f)], inner.Transitions.Select(t => (t.From, t.To, t.Duration)));
        Assert.Equal(new GraphCondition("up", TransitionCompare.LessOrEqual, "0.5"), Assert.Single(inner.Transitions[1].Conditions));

        GraphDocument saved = GraphDocument.Parse(graph.ToXml(), "saved.wagh", AssetFormats.AnimationGraph);
        Assert.Same(saved, AnimationGraphUpgrade.Upgrade(saved));
        Assert.Equal(graph.ToXml(), saved.ToXml());
    }

    [Fact]
    public void TheNodesOfAMachineAreFoundAndMadeToo()
    {
        Assert.All(AnimationGraphRegistry.MachineNodes, def => Assert.Same(def, AnimationGraphRegistry.Find(def.Type)));
        GraphNode machine = AnimationGraphRegistry.CreateNode("m", AnimationGraphRegistry.Machine, 0f, 0f);
        Assert.Equal(machine.FindProperty("default")!.Value, Assert.Single(machine.Inner!.Nodes).Id);
    }
}
