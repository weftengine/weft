using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Editor.Panels;
using Xunit;
using GraphNode = Weft.Content.Graphs.GraphNode;
using GraphPin = Weft.Content.Graphs.GraphPin;

namespace Weft.Editor.Tests;

public sealed class GraphStyleTests
{
    private static readonly string[] KnownCategories = ["Output", "Constants", "Inputs", "Textures", "Math", "Clips", "Blending", "Flow"];

    [Fact]
    public void EveryCategoryOfTheTwoRegistriesHasAStyleOfItsOwn()
    {
        string[] used = [.. MaterialGraphRegistry.All.Select(d => d.Category).Concat(AnimationGraphRegistry.All.Select(d => d.Category)).Distinct()];
        Assert.All(used, category => Assert.Contains(category, KnownCategories));
    }

    [Fact]
    public void PinsOfDifferentValueTypesHaveDifferentColours()
    {
        string[] types = ["float", "vec2", "vec3", "vec4", "texture", "pose"];
        Assert.Equal(types.Length, types.Select(t => GraphStyle.PinColor(t).Pin).Distinct().Count());
        Assert.Equal(GraphStyle.PinColor("float"), GraphStyle.PinColor("anything else"));
    }

    [Fact]
    public void AColourKeepsItsChannelsWhenItsTransparencyChanges()
    {
        uint color = GraphStyle.Abgr(0x11, 0x22, 0x33);
        uint faded = GraphStyle.WithAlpha(color, 0x40);
        Assert.Equal(0x40u, faded >> 24);
        Assert.Equal(color & 0x00FFFFFFu, faded & 0x00FFFFFFu);
    }

    [Fact]
    public void AnUnconnectedInputShowsItsOwnPropertyOrThePinsDefault()
    {
        GraphDocument doc = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        GraphNode output = doc.FindNode("out")!;
        GraphPin roughness = output.FindPin("roughness", GraphPinDirection.In)!;
        Assert.Equal([0.5f], MaterialGraphProperties.PinValue(output, roughness)!);

        GraphNode edited = output with { Properties = [.. output.Properties, GraphProperty.Text(MaterialGraphRegistry.DefaultPropertyPrefix + "roughness", "0.9")] };
        Assert.Equal([0.9f], MaterialGraphProperties.PinValue(edited, roughness)!);
        Assert.True(MaterialGraphProperties.IsPinDefault(MaterialGraphRegistry.DefaultPropertyPrefix + "roughness"));
        Assert.False(MaterialGraphProperties.IsPinDefault("value"));

        // An output pin has no value of its own.
        GraphPin rgb = doc.FindNode("color")!.FindPin("rgb", GraphPinDirection.Out)!;
        Assert.Null(MaterialGraphProperties.PinValue(doc.FindNode("color")!, rgb));
    }
}
