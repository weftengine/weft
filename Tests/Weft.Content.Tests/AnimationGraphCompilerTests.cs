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
        AnimationGraphCompileResult result = Compile(Machine("<Node id=\"run\" type=\"state\"><Property name=\"name\" value=\"Run\"/><Property name=\"clip\" value=\"RunClip\"/><Property name=\"speed\" value=\"1.5\"/><Event at=\"0.4\" name=\"Footstep\"/></Node>"
            + "<Transition from=\"a\" to=\"run\" duration=\"0.25\"><Condition parameter=\"speed\" is=\"greaterOrEqual\" value=\"1\"/></Transition><Transition from=\"run\" to=\"a\"><Condition parameter=\"speed\" is=\"less\" value=\"0.5\"/></Transition>"));
        Assert.True(result.Success);
        CompiledAnimNode compiledSm = result.Graph!.Nodes[0];
        Assert.Equal([("a", "A", true, 1f), ("b", "B", true, 1f), ("Run", "RunClip", true, 1.5f)], compiledSm.States.Select(s => (s.Name, s.ClipName, s.Loop, s.Speed)));
        Assert.Equal([(0, 2, 0.25f), (2, 0, 0.2f)], compiledSm.Transitions.Select(t => (t.From, t.To, t.Duration)));
        Assert.Equal(new AnimationConditionDef(0, TransitionCompare.GreaterOrEqual, 1f), Assert.Single(compiledSm.Transitions[0].Conditions));
        Assert.Equal([new GraphEvent("Footstep", GraphEventMoment.Time, 0.4f)], compiledSm.States[2].Events);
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
    public void AnInputOfABlendWithoutAThresholdIsSaid()
    {
        string Blend(string thresholds) => $"<Node id=\"b\" type=\"blend.1d\"><Pin name=\"p0\" direction=\"in\"/><Pin name=\"p1\" direction=\"in\"/><Pin name=\"out\" direction=\"out\"/><Property name=\"param\" value=\"speed\"/><Property name=\"thresholds\" value=\"{thresholds}\"/></Node>"
            + "<Node id=\"c\" type=\"clip.sample\"><Pin name=\"out\" direction=\"out\"/><Property name=\"clip\" value=\"Run\"/></Node>"
            + Out + "<Link from=\"c\" fromPin=\"out\" to=\"b\" toPin=\"p1\"/><Link from=\"b\" fromPin=\"out\" to=\"o\" toPin=\"in\"/>";

        Assert.True(Compile(Blend("0,1")).Success);
        AnimationGraphProblem problem = Assert.Single(Compile(Blend("0")).Problems);
        Assert.Equal("b", problem.Node);
        Assert.Contains("threshold", problem.Message, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0 0, 1.5 -2, 0 1", null)]
    [InlineData("0 0, unlinked, 0 1", null)] // what is at an input that is not linked does not matter
    [InlineData("0 0, 1 0", "2 points")]
    [InlineData("0 0, 1 0, 1", "'1'")]
    [InlineData("0 0, 1 0, 1 NaN", "'1 NaN'")]
    [InlineData("0 1, 1 0, 0 1", "(0 1)")]
    public void ABlendOverTwoParametersHasAPointForEachLinkedInput(string points, string? problem)
    {
        string blend = "<Node id=\"b\" type=\"blend.2d\"><Pin name=\"p0\" direction=\"in\"/><Pin name=\"p1\" direction=\"in\"/><Pin name=\"p2\" direction=\"in\"/><Pin name=\"out\" direction=\"out\"/>"
            + $"<Property name=\"param\" value=\"speed\"/><Property name=\"paramY\" value=\"speed\"/><Property name=\"points\" value=\"{points}\"/></Node>"
            + "<Node id=\"c\" type=\"clip.sample\"><Pin name=\"out\" direction=\"out\"/><Property name=\"clip\" value=\"Run\"/></Node>"
            + Out + "<Link from=\"c\" fromPin=\"out\" to=\"b\" toPin=\"p0\"/><Link from=\"c\" fromPin=\"out\" to=\"b\" toPin=\"p2\"/><Link from=\"b\" fromPin=\"out\" to=\"o\" toPin=\"in\"/>";

        AnimationGraphCompileResult result = Compile(blend);

        if (problem is not null)
        {
            Assert.Contains(problem, Assert.Single(result.Problems).Message, System.StringComparison.Ordinal);
            Assert.Equal("b", result.Problems[0].Node);
            return;
        }

        CompiledAnimNode node = result.Graph!.Nodes.Single(static n => n.Type == AnimationGraphRegistry.Blend2D);
        Assert.Equal([System.Numerics.Vector2.Zero, System.Numerics.Vector2.UnitY], node.Plane!.Points);
        Assert.Equal((0, 0), (node.Parameter, node.ParameterY));
        Assert.Contains("'sped'", Assert.Single(Compile(blend.Replace("paramY\" value=\"speed", "paramY\" value=\"sped", System.StringComparison.Ordinal)).Problems).Message, System.StringComparison.Ordinal);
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
    public void TheNodesOfAMachineAreFoundAndMadeToo()
    {
        Assert.All(AnimationGraphRegistry.MachineNodes, def => Assert.Same(def, AnimationGraphRegistry.Find(def.Type)));
        GraphNode machine = AnimationGraphRegistry.CreateNode("m", AnimationGraphRegistry.Machine, 0f, 0f);
        Assert.Equal(machine.FindProperty("default")!.Value, Assert.Single(machine.Inner!.Nodes).Id);
    }

    [Fact]
    public void ANodeSaysWhichGoalItLetsGo()
    {
        static AnimationGraphCompileResult Compiled(params string[] goals)
        {
            string[] ids = ["c", .. goals.Select(static (_, i) => $"r{i}"), "o"];
            return AnimationGraphCompiler.Compile(new GraphDocument
            {
                Format = AssetFormats.AnimationGraph,
                Parameters = [new GraphParameter("jump", GraphParameterType.Number)],
                Nodes =
                [
                    AnimationGraphRegistry.CreateNode("c", AnimationGraphRegistry.Clip, 0f, 0f),
                    .. goals.Select(static (goal, i) => AnimationGraphRegistry.CreateNode($"r{i}", AnimationGraphRegistry.Release, 0f, 0f) with { Properties = [GraphProperty.Text("goal", goal), GraphProperty.Text("param", "jump")] }),
                    AnimationGraphRegistry.CreateNode("o", AnimationGraphRegistry.Output, 0f, 0f),
                ],
                Links = [.. ids.Zip(ids.Skip(1), static (from, to) => new GraphLink(from, "out", to, "in"))],
            });
        }

        AnimationGraphCompileResult result = Compiled("feet", "LeftHand");
        Assert.Empty(result.Problems);
        CompiledAnimNode node = Assert.Single(result.Graph!.Nodes, static n => n.Goal == "LeftHand");
        Assert.Equal((0, 1f), (node.Parameter, node.Weight));
        Assert.Contains("names no goal", Assert.Single(Compiled("feet", " ").Problems).Message, System.StringComparison.Ordinal);
        Assert.Empty(Compiled([.. Enumerable.Range(0, 8).Select(static i => $"j{i}"), "j0"]).Problems);
        Assert.Contains("more than 8 goals", Assert.Single(Compiled([.. Enumerable.Range(0, 10).Select(static i => $"j{i}")]).Problems).Message, System.StringComparison.Ordinal);
    }
}
