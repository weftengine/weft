using System.Globalization;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;

namespace Weft.Rendering.Tests;

/// <summary>Small animation graphs for the tests: one node that is linked to the output, and state machines.</summary>
internal static class TestGraphs
{
    /// <summary>A node of <paramref name="type"/> with these properties alone.</summary>
    public static GraphNode Node(string id, string type, params (string Name, string Value)[] properties) =>
        AnimationGraphRegistry.CreateNode(id, type, 0f, 0f) with { Properties = [.. properties.Select(p => GraphProperty.Text(p.Name, p.Value))] };

    /// <summary>A blend of <paramref name="type"/> with <paramref name="inputs"/> inputs, <c>p0</c> and on.</summary>
    public static GraphNode Blend(string id, string type, int inputs, params (string Name, string Value)[] properties) => Node(id, type, properties) with
    {
        Pins = [.. Enumerable.Range(0, inputs).Select(static i => new GraphPin($"p{i}", GraphPinDirection.In, "pose")), new GraphPin("out", GraphPinDirection.Out, "pose")],
    };

    /// <summary>A graph of <paramref name="node"/> alone, whose parameters are numbers.</summary>
    public static GraphDocument Of(GraphNode node, params string[] parameters) => Of([node], [new GraphLink(node.Id, "out", "o", "in")], parameters);

    /// <summary>A graph of <paramref name="nodes"/> and an output, <c>o</c>.</summary>
    public static GraphDocument Of(GraphNode[] nodes, GraphLink[] links, params string[] parameters) => new()
    {
        Format = AssetFormats.AnimationGraph,
        Parameters = [.. parameters.Select(static name => new GraphParameter(name, GraphParameterType.Number))],
        Nodes = [.. nodes, AnimationGraphRegistry.CreateNode("o", AnimationGraphRegistry.Output, 0f, 0f)],
        Links = links,
    };

    /// <summary>A state called as its clip is, unless it is said.</summary>
    public static GraphNode State(string id, string clip, bool loop = true, float speed = 1f, params GraphEvent[] events) =>
        Node(id, AnimationGraphRegistry.State, ("clip", clip), ("loop", loop ? "true" : "false"), ("speed", speed.ToString(CultureInfo.InvariantCulture))) with { Events = events };

    /// <summary>A state machine that starts in the first of <paramref name="states"/>.</summary>
    public static GraphNode Machine(GraphNode[] states, params GraphTransition[] transitions) =>
        Node("m", AnimationGraphRegistry.Machine, ("default", states[0].Id)) with { Inner = new GraphDocument { Format = AssetFormats.AnimationGraph, Nodes = states, Transitions = transitions } };

    /// <summary>A transition with one condition.</summary>
    public static GraphTransition Goes(string from, string to, string parameter, TransitionCompare compare, string value, float duration) =>
        new(from, to) { Duration = duration, Conditions = [new GraphCondition(parameter, compare, value)] };

    /// <summary>An event at a time of the clip.</summary>
    public static GraphEvent At(float time, string name) => new(name, GraphEventMoment.Time, time);
}
