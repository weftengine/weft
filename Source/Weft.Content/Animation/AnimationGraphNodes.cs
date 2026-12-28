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

/// <summary>Definition of a node type in an animation graph (<c>.wagh</c>).</summary>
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

/// <summary>Registry of built-in animation graph node types (<c>.wagh</c> files).</summary>
public static class AnimationGraphRegistry
{
    /// <summary>The node that gives a graph its pose.</summary>
    public const string Output = "output.pose";

    /// <summary>A node that plays a clip.</summary>
    public const string Clip = "clip.sample";

    /// <summary>A blend of two poses.</summary>
    public const string Blend = "blend.lerp";

    /// <summary>A blend of poses along one parameter: as many as its node has inputs.</summary>
    public const string Blend1D = "blend.1d";

    /// <summary>A blend of poses over two parameters, each at its point of a plane: as many as its node has inputs.</summary>
    public const string Blend2D = "blend.2d";

    /// <summary>A pose over another, for the whole body or a part.</summary>
    public const string Layer = "blend.layer";

    /// <summary>The <c>mode</c> of a <see cref="Layer"/> that is shown in the place of the pose under it.</summary>
    public const string LayerReplaces = "replace";

    /// <summary>The <c>mode</c> of a <see cref="Layer"/> that is added to the pose under it: what it does away from its <c>from</c>.</summary>
    public const string LayerAdds = "add";

    /// <summary>The <c>from</c> of a <see cref="Layer"/> that is added as what its clips do away from where they start.</summary>
    public const string LayerFromStart = "start";

    /// <summary>The <c>from</c> of a <see cref="Layer"/> that is added as what it is away from the rest pose.</summary>
    public const string LayerFromRest = "rest";

    /// <summary>The <c>space</c> of a <see cref="Layer"/> whose joints are turned relative to what they hang from.</summary>
    public const string LayerInJoints = "joint";

    /// <summary>The <c>space</c> of a <see cref="Layer"/> whose joints are turned as they are in the character, whatever the joints under them do.</summary>
    public const string LayerInCharacter = "character";

    /// <summary>Where the actions of a slot, which scripts play, show over the pose that comes in: as a <see cref="Layer"/> does, with its <c>mask</c>, <c>mode</c>, <c>from</c> and <c>space</c>.</summary>
    public const string Slot = "action.slot";

    /// <summary>Has a goal let go while the pose that goes through it shows: the feet leave the ground in a jump, a hand leaves the rifle to reload. Its <c>goal</c> is <see cref="GoalFeet"/>, <see cref="GoalLook"/>, or the joint that a goal is for.</summary>
    public const string Release = "goal.release";

    /// <summary>The <c>goal</c> of a <see cref="Release"/> node that is the ground under the feet.</summary>
    public const string GoalFeet = "feet";

    /// <summary>The <c>goal</c> of a <see cref="Release"/> node that is what the character looks at.</summary>
    public const string GoalLook = "look";

    /// <summary>How many goals the <see cref="Release"/> nodes of one graph can name, those of its sub-graphs included.</summary>
    public const int MaxGoals = 8;

    /// <summary>A state machine: the graph inside the node holds its <see cref="State"/> nodes and the transitions between them.</summary>
    public const string Machine = "state.machine";

    /// <summary>Another animation graph file, in the place of the node: its <see cref="GraphProperty"/> asset <c>graph</c>.</summary>
    public const string Use = "graph.use";

    /// <summary>A state, in the graph of a <see cref="Machine"/>. It plays a clip, or the graph inside the node.</summary>
    public const string State = "state";

    /// <summary>Whatever state is played, in the graph of a <see cref="Machine"/>: where transitions start that do not mind.</summary>
    public const string AnyState = "state.any";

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
            new Dictionary<string, string> { ["clip"] = "", ["loop"] = "true", ["speed"] = "1", ["offset"] = "0", ["mirror"] = "false" }),
        new(
            "blend.lerp",
            "Blend",
            "Blending",
            [new("a", GraphPinDirection.In), new("b", GraphPinDirection.In), new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["param"] = "", ["weight"] = "0.5", ["sync"] = "false" }),
        new(
            "blend.1d",
            "Blend 1D",
            "Blending",
            [
                new("p0", GraphPinDirection.In),
                new("p1", GraphPinDirection.In),
                new("out", GraphPinDirection.Out),
            ],
            new Dictionary<string, string> { ["param"] = "speed", ["thresholds"] = "0,1", ["sync"] = "true" }),
        new(
            Blend2D,
            "Blend 2D",
            "Blending",
            [
                new("p0", GraphPinDirection.In),
                new("p1", GraphPinDirection.In),
                new("out", GraphPinDirection.Out),
            ],
            new Dictionary<string, string> { ["param"] = "", ["paramY"] = "", ["points"] = "0 0, 0 1", ["sync"] = "true" }),
        new(
            Layer,
            "Layer Blend",
            "Blending",
            [new("base", GraphPinDirection.In), new("layer", GraphPinDirection.In), new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["param"] = "", ["weight"] = "1", ["mask"] = "", ["mode"] = LayerReplaces, ["from"] = LayerFromStart, ["space"] = LayerInJoints }),
        new(
            Slot,
            "Action Slot",
            "Blending",
            [new("in", GraphPinDirection.In), new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["slot"] = "", ["mask"] = "", ["mode"] = LayerReplaces, ["from"] = LayerFromStart, ["space"] = LayerInJoints }),
        new(
            Release,
            "Release Goal",
            "Blending",
            [new("in", GraphPinDirection.In), new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["goal"] = GoalFeet, ["param"] = "", ["weight"] = "1" }),
        new(
            "state.machine",
            "State Machine",
            "Flow",
            [new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["default"] = FirstState }),
        new(
            Use,
            "Sub-graph",
            "Flow",
            [new("out", GraphPinDirection.Out)],
            new Dictionary<string, string> { ["graph"] = "" }),
    ];

    /// <summary>The nodes of the graph inside a state machine: they have no pins, transitions go between them.</summary>
    public static IReadOnlyList<AnimationNodeDef> MachineNodes { get; } =
    [
        new(State, "State", "Flow", [], new Dictionary<string, string> { ["name"] = "State", ["clip"] = "", ["loop"] = "true", ["speed"] = "1", ["offset"] = "0", ["mirror"] = "false" }),
        new(AnyState, "Any State", "Any state", [], EmptyProps),
    ];

    private const string FirstState = "s1";

    /// <summary>Finds the node definition for <paramref name="type"/>, or <c>null</c>.</summary>
    public static AnimationNodeDef? Find(string type) => Find(All, type) ?? Find(MachineNodes, type);

    private static AnimationNodeDef? Find(IReadOnlyList<AnimationNodeDef> nodes, string type)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Type == type)
            {
                return nodes[i];
            }
        }

        return null;
    }

    /// <summary>Creates a <see cref="GraphNode"/> with default pins and properties for <paramref name="type"/>; a state machine has a first state.</summary>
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

        return new GraphNode(id, type, x, y, pins, props)
        {
            Inner = type == Machine ? new GraphDocument { Format = AssetFormats.AnimationGraph, Nodes = [CreateNode(FirstState, State, 0f, 0f)] } : null,
        };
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
            Format = AssetFormats.AnimationGraph,
            Nodes = [sample, output],
            Links = [new GraphLink("n1", "out", "n2", "in")],
        };
    }
}
