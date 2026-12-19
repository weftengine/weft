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
        Assert.Equal(TransitionCompare.GreaterOrEqual, compiledSm.Transitions[0].Compare);
        Assert.Single(compiledSm.Events);
        Assert.Equal("Footstep", compiledSm.Events[0].EventName);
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
}
