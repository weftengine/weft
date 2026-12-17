using System.Collections.Generic;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Core.Assets;

namespace Weft.Content.Animation;

/// <summary>Definition of a pin on an animation graph node.</summary>
/// <param name="Name">Pin identifier.</param>
/// <param name="Direction">Input or output.</param>
/// <param name="PinType">Pin value type (<c>pose</c>).</param>
public sealed record AnimationPinDef(string Name, GraphPinDirection Direction, string PinType = "pose");

/// <summary>Definition of a node type in an animation <c>.wgph</c> graph.</summary>
/// <param name="Type">Unique node type identifier.</param>
/// <param name="DisplayName">Human-readable title in the editor.</param>
/// <param name="Category">Menu category in the editor.</param>
/// <param name="Pins">Pin definitions.</param>
/// <param name="DefaultProperties">Default property key-value pairs.</param>
public sealed record AnimationNodeDef(
    string Type,
    string DisplayName,
    string Category,
    IReadOnlyList<AnimationPinDef> Pins,
    IReadOnlyDictionary<string, string> DefaultProperties);

/// <summary>Registry of built-in animation graph node types (<c>Kind == "animation"</c>).</summary>
public static class AnimationGraphRegistry
{
    /// <summary>Graph kind identifier for animation graphs.</summary>
    public const string Kind = "animation";

    private static readonly Dictionary<string, string> EmptyProps = new();

    /// <summary>All registered animation node definitions.</summary>
    public static IReadOnlyList<AnimationNodeDef> All { get; } =
    [
        new(
            "output.pose",
            "Pose Output",
            "Output",
            [new("in", GraphPinDirection.In)],
            EmptyProps),
        new(
            "clip.sample",
            "Sample Clip",
            "Clips",
            [new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["clip"] = "", ["loop"] = "true", ["speed"] = "1" }),
        new(
            "blend.lerp",
            "Blend",
            "Blending",
            [new("a", GraphPinDirection.In), new("b", GraphPinDirection.In), new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["param"] = "", ["weight"] = "0.5" }),
        new(
            "blend.1d",
            "Blend 1D",
            "Blending",
            [
                new("p0", GraphPinDirection.In),
                new("p1", GraphPinDirection.In),
                new("p2", GraphPinDirection.In),
                new("p3", GraphPinDirection.In),
                new("out", GraphPinDirection.Out),
            ],
            new Dictionary<string, string> { ["param"] = "speed", ["thresholds"] = "0,0.5,1" }),
        new(
            "blend.additive",
            "Layer Blend",
            "Blending",
            [new("base", GraphPinDirection.In), new("layer", GraphPinDirection.In), new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["param"] = "", ["weight"] = "1", ["maskJoint"] = "" }),
        new(
            "state.machine",
            "State Machine",
            "Flow",
            [new("out", GraphPinDirection.Out)],
            new Dictionary<string, string>
            {
                ["defaultState"] = "Idle",
                ["states"] = "Idle:Idle:true:1",
                ["transitions"] = "",
                ["events"] = "",
            }),
    ];

    /// <summary>Finds the node definition for <paramref name="type"/>, or <c>null</c>.</summary>
    public static AnimationNodeDef? Find(string type)
    {
        for (int i = 0; i < All.Count; i++)
        {
            if (All[i].Type == type)
            {
                return All[i];
            }
        }

        return null;
    }

    /// <summary>Creates a <see cref="GraphNode"/> with default pins and properties for <paramref name="type"/>.</summary>
    public static GraphNode CreateNode(string id, string type, float x, float y)
    {
        AnimationNodeDef? def = Find(type);
        var pins = new List<GraphPin>();
        var props = new List<GraphProperty>();
        if (def is not null)
        {
            foreach (AnimationPinDef p in def.Pins)
            {
                pins.Add(new GraphPin(p.Name, p.Direction, p.PinType));
            }

            foreach (KeyValuePair<string, string> kv in def.DefaultProperties)
            {
                props.Add(GraphProperty.Text(kv.Key, kv.Value));
            }
        }

        return new GraphNode(id, type, x, y, pins, props);
    }

    /// <summary>Creates a default animation graph with the given <paramref name="uid"/>, sampling <paramref name="defaultClip"/> into <c>output.pose</c>.</summary>
    public static GraphDocument CreateDefaultGraph(AssetUid uid, string defaultClip = "Idle")
    {
        GraphNode sample = CreateNode("n1", "clip.sample", 100f, 100f);
        var props = new List<GraphProperty>(sample.Properties.Count);
        foreach (GraphProperty p in sample.Properties)
        {
            props.Add(p.Name == "clip" ? GraphProperty.Text("clip", defaultClip) : p);
        }

        sample = sample with { Properties = props };
        GraphNode output = CreateNode("n2", "output.pose", 380f, 100f);
        return new GraphDocument
        {
            Uid = uid,
            Version = AssetFormats.Graph.Version,
            Kind = Kind,
            Nodes = [sample, output],
            Links = [new GraphLink("n1", "out", "n2", "in")],
        };
    }
}
