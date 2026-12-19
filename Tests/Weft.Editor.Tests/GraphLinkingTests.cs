using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Editor.Graphs;
using Xunit;

namespace Weft.Editor.Tests;

public sealed class GraphLinkingTests
{
    [Theory]
    [InlineData("float", "vec3", true)]
    [InlineData("vec4", "vec2", true)]
    [InlineData("vec3", "vec3", true)]
    [InlineData("pose", "pose", true)]
    [InlineData("pose", "float", false)]
    [InlineData("", "pose", true)]
    public void TwoPinsFitWhenTheirTypesAreTheSameOrBothNumbers(string a, string b, bool fit) =>
        Assert.Equal(fit, GraphLinking.Compatible(a, b));

    [Fact]
    public void ALinkGoesToTheFirstPinOfTheSameTypeThatIsFreeThenToOneThatFits()
    {
        GraphDocument doc = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        GraphNode output = doc.FindNode("out")!;                                  // baseColor vec3 is linked by the default graph
        GraphPin vec3Out = doc.FindNode("color")!.FindPin("rgb", GraphPinDirection.Out)!;
        GraphPin floatOut = doc.FindNode("color")!.FindPin("a", GraphPinDirection.Out)!;

        // A vec3 prefers the vec3 inputs that are free: baseColor is taken, so normal (the next vec3).
        Assert.Equal("normal", GraphLinking.FirstCompatiblePin(doc, output, vec3Out)!.Name);
        // A float takes the first float input, alpha.
        Assert.Equal("alpha", GraphLinking.FirstCompatiblePin(doc, output, floatOut)!.Name);
        // An output of a node faces the other way: from an input pin, the first output that fits.
        GraphNode split = MaterialGraphRegistry.CreateNode("s", "math.split");
        GraphPin alphaIn = output.FindPin("alpha", GraphPinDirection.In)!;
        Assert.Equal("x", GraphLinking.FirstCompatiblePin(doc, split, alphaIn)!.Name);
    }

    [Fact]
    public void WhenEveryPinThatFitsIsTakenTheFirstOneIsStillOffered()
    {
        GraphDocument doc = AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New());   // n1 clip -> n2 output, whose only input is taken
        GraphNode output = doc.FindNode("n2")!;
        GraphPin poseOut = doc.FindNode("n1")!.FindPin("out", GraphPinDirection.Out)!;

        Assert.Equal("in", GraphLinking.FirstCompatiblePin(doc, output, poseOut)!.Name);
        Assert.Null(GraphLinking.FirstCompatiblePin(doc, doc.FindNode("n1")!, poseOut));   // a clip has no input
    }

    [Fact]
    public void ANodeTypeIsOfferedForADraggedLinkOnlyWhenItHasAPinThatFits()
    {
        GraphDocument doc = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        GraphPin rgb = doc.FindNode("color")!.FindPin("rgb", GraphPinDirection.Out)!;

        string[] fromOutput = [.. GraphKind.Material.Addable(doc, rgb).Select(k => k.Type)];
        Assert.Contains("math.add", fromOutput);
        Assert.DoesNotContain("input.uv", fromOutput);                 // nothing to receive a link
        Assert.DoesNotContain("output.surface", fromOutput);           // the graph has one already

        GraphPin alphaIn = doc.FindNode("out")!.FindPin("alpha", GraphPinDirection.In)!;
        string[] fromInput = [.. GraphKind.Material.Addable(doc, alphaIn).Select(k => k.Type)];
        Assert.Contains("const.float", fromInput);
        Assert.Contains("input.uv", fromInput);
        Assert.DoesNotContain("output.surface", fromInput);

        Assert.Contains("output.surface", GraphKind.Material.Addable(new GraphDocument { Format = AssetFormats.VisualShader }).Select(k => k.Type));
    }

    [Fact]
    public void BothKindsListTheTypesOfTheirRegistriesWithTheirPins()
    {
        Assert.Equal(MaterialGraphRegistry.All.Select(d => d.Type), GraphKind.Material.Nodes.Select(n => n.Type));
        Assert.Equal(AnimationGraphRegistry.All.Select(d => d.Type), GraphKind.Animation.Nodes.Select(n => n.Type));
        Assert.Equal(7, GraphKind.Material.Find("output.surface")!.Pins.Count);
        Assert.True(GraphKind.Material.Find("output.surface")!.Unique);
        Assert.True(GraphKind.Animation.Find("output.pose")!.Unique);
        Assert.Same(GraphKind.Animation, GraphKind.For(AssetFormats.AnimationGraph));
        Assert.Same(GraphKind.Material, GraphKind.For(AssetFormats.VisualShader));
    }

    [Fact]
    public void ACompileMessageNamesTheNodeItIsAbout()
    {
        GraphDocument doc = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());

        Assert.Equal("tex", GraphLinking.NodeNamedIn(doc, "Node 'tex' has unknown type 'x.y'."));
        Assert.Equal("out", GraphLinking.NodeNamedIn(doc, "The 'unknown' thing and 'out' too"));
        Assert.Null(GraphLinking.NodeNamedIn(doc, "The visual shader contains a cycle."));
        Assert.Null(GraphLinking.NodeNamedIn(doc, "Node 'ghost' is missing."));
    }
}
