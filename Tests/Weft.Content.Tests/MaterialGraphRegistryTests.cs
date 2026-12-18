using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>What the node registry says about the properties of each node type: the editor draws a widget of each kind from it.</summary>
public sealed class MaterialGraphRegistryTests
{
    [Fact]
    public void EveryPropertyDescribesItsKindWithWhatThatKindNeeds()
    {
        foreach (MaterialNodeDef def in MaterialGraphRegistry.All)
        {
            Assert.Equal(def.Properties.Count, def.Properties.Select(p => p.Name).Distinct().Count());
            foreach (MaterialPropertyDef property in def.Properties)
            {
                switch (property.Kind)
                {
                    case MaterialPropertyKind.Choice:
                        Assert.NotEmpty(property.Options!);
                        Assert.Contains(property.Default, property.Options!);
                        break;
                    case MaterialPropertyKind.Asset:
                        Assert.False(string.IsNullOrEmpty(property.AssetType), def.Type);
                        break;
                    case MaterialPropertyKind.Float:
                        Assert.Single(property.Default.Split(' '));
                        break;
                    case MaterialPropertyKind.Vec2:
                        Assert.Equal(2, property.Default.Split(' ').Length);
                        break;
                    case MaterialPropertyKind.Vec3:
                        Assert.Equal(3, property.Default.Split(' ').Length);
                        break;
                    case MaterialPropertyKind.Color:
                        Assert.Equal(4, property.Default.Split(' ').Length);
                        break;
                }
            }
        }
    }

    [Fact]
    public void TheConstantsAndTheTextureNodeDescribeTheirProperties()
    {
        Assert.Equal(MaterialPropertyKind.Float, Property("const.float", "value").Kind);
        Assert.Equal(MaterialPropertyKind.Vec2, Property("const.vec2", "value").Kind);
        Assert.Equal(MaterialPropertyKind.Vec3, Property("const.vec3", "value").Kind);
        Assert.Equal(MaterialPropertyKind.Color, Property("const.color", "value").Kind);

        MaterialPropertyDef slot = Property("texture.sample", "slot");
        Assert.Equal(MaterialPropertyKind.Choice, slot.Kind);
        Assert.Equal(MaterialGraphRegistry.TextureSlots, slot.Options);
        Assert.Equal(["baseColor", "metallicRoughness", "normal", "occlusion", "emissive"], MaterialGraphRegistry.TextureSlots);
        Assert.Equal(MaterialGraphCompiler.SampledSlots, MaterialGraphRegistry.TextureSlots);

        MaterialPropertyDef texture = Property("texture.sample", "texture");
        Assert.Equal(MaterialPropertyKind.Asset, texture.Kind);
        Assert.Equal("texture", texture.AssetType);
        Assert.False(string.IsNullOrEmpty(texture.EmptyText));
    }

    [Fact]
    public void ANewNodeGetsTheDefaultsOfItsPropertiesExceptAnAssetOnlyAnAssetChosenAddsOne()
    {
        GraphNode texture = MaterialGraphRegistry.CreateNode("t", "texture.sample");
        Assert.Equal("baseColor", Assert.Single(texture.Properties).Value);
        Assert.Equal("slot", texture.Properties[0].Name);

        Assert.Equal("1 1 1 1", MaterialGraphRegistry.CreateNode("c", "const.color").FindProperty("value")!.Value);
        Assert.Empty(MaterialGraphRegistry.CreateNode("a", "math.add").Properties);
    }

    [Fact]
    public void TheSurfaceOutputHasANameOfItsOwn()
    {
        Assert.Equal("output.surface", MaterialGraphRegistry.SurfaceOutput);
        Assert.NotNull(MaterialGraphRegistry.Find(MaterialGraphRegistry.SurfaceOutput));
        Assert.Contains(MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).Nodes, n => n.Type == MaterialGraphRegistry.SurfaceOutput);
    }

    [Fact]
    public void BothGraphRegistriesStartAGraphFromAUid()
    {
        AssetUid uid = AssetUid.New();
        foreach ((string kind, GraphDocument graph) in new[]
        {
            (MaterialGraphRegistry.Kind, MaterialGraphRegistry.CreateDefaultGraph(uid)),
            (AnimationGraphRegistry.Kind, AnimationGraphRegistry.CreateDefaultGraph(uid)),
        })
        {
            Assert.Equal(kind, graph.Kind);
            Assert.Equal(uid, graph.Uid);
            Assert.Equal(AssetFormats.Graph.Version, graph.Version);
            Assert.NotEmpty(graph.Nodes);
        }

        GraphDocument walking = AnimationGraphRegistry.CreateDefaultGraph(uid, "Walk");
        Assert.Equal("Walk", walking.Nodes.Single(n => n.Type == "clip.sample").FindProperty("clip")!.Value);
    }

    private static MaterialPropertyDef Property(string type, string name) =>
        MaterialGraphRegistry.Find(type)!.Properties.Single(p => p.Name == name);
}
