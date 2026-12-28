using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>
/// The inputs of a blend that takes any number of poses: after each link that is made or removed it has one free input at its end, for the next pose. With the input comes where it plays alone: the value
/// of the parameter, or the point of the two.
/// </summary>
public static class BlendInputs
{
    /// <summary>The inputs that a blend has at least: with fewer there is nothing to blend.</summary>
    public const int Fewest = 2;

    /// <summary>
    /// <paramref name="after"/>, an edit of <paramref name="before"/>, with the inputs fitted of each blend whose links the edit changed. A blend that is only moved or copied without its links keeps the inputs it has.
    /// </summary>
    public static GraphDocument Fit(GraphDocument before, GraphDocument after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (ReferenceEquals(before.Links, after.Links))
        {
            return after;
        }

        List<GraphNode>? nodes = null;
        for (int i = 0; i < after.Nodes.Count; i++)
        {
            GraphNode node = after.Nodes[i];
            if (!TakesAny(node))
            {
                continue;
            }

            HashSet<string> linked = LinkedTo(after, node.Id);
            if (!linked.SetEquals(LinkedTo(before, node.Id)))
            {
                (nodes ??= [.. after.Nodes])[i] = Fit(node, linked);
            }
        }

        return nodes is null ? after : after with { Nodes = nodes };
    }

    /// <summary><paramref name="graph"/>, as it was read from its file, with a free input at the end of each blend that has none there, in the graphs inside its nodes too: one written by hand may have all of them linked.</summary>
    public static GraphDocument Open(GraphDocument graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        List<GraphNode>? nodes = null;
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            GraphNode node = graph.Nodes[i];
            GraphNode opened = TakesAny(node) ? node with { Pins = Pins(node, LinkedTo(graph, node.Id), trim: false) } : node;
            if (node.Inner is { } inner && Open(inner) is { } within && !ReferenceEquals(within, inner))
            {
                opened = opened with { Inner = within };
            }

            if (!ReferenceEquals(opened, node))
            {
                (nodes ??= [.. graph.Nodes])[i] = opened;
            }
        }

        return nodes is null ? graph : graph with { Nodes = nodes };
    }

    /// <summary>Whether <paramref name="node"/> is such a blend.</summary>
    public static bool TakesAny(GraphNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.Type is AnimationGraphRegistry.Blend1D or AnimationGraphRegistry.Blend2D;
    }

    private static HashSet<string> LinkedTo(GraphDocument graph, string node) => [.. graph.Links.Where(link => link.ToNode == node).Select(static link => link.ToPin)];

    private static GraphNode Fit(GraphNode node, HashSet<string> linked)
    {
        GraphNode fitted = node with { Pins = Pins(node, linked, trim: true) };
        GraphProperty places = node.Type == AnimationGraphRegistry.Blend1D ? BlendThresholds.ToProperty(BlendThresholds.Of(fitted)) : BlendPoints.ToProperty(BlendPoints.Of(fitted, linked));
        return fitted with { Properties = [.. node.Properties.Where(property => property.Name != places.Name), places] };
    }

    // The inputs up to the last one that is linked and a free one after it, then the output.
    private static GraphPin[] Pins(GraphNode node, HashSet<string> linked, bool trim)
    {
        List<GraphPin> inputs = [.. node.Pins.Where(static pin => pin.Direction == GraphPinDirection.In)];
        GraphPin[] others = [.. node.Pins.Where(static pin => pin.Direction != GraphPinDirection.In)];
        int wanted = Math.Max(Fewest, inputs.FindLastIndex(pin => linked.Contains(pin.Name)) + 2);
        if (trim && inputs.Count > wanted)
        {
            inputs.RemoveRange(wanted, inputs.Count - wanted);
        }

        for (int number = inputs.Count; inputs.Count < wanted && inputs.Count + others.Length < GraphDocument.MaxPinsPerNode; number++)
        {
            string name = string.Create(CultureInfo.InvariantCulture, $"p{number}");
            if (node.FindPin(name, GraphPinDirection.In) is null)
            {
                inputs.Add(new GraphPin(name, GraphPinDirection.In, "pose"));
            }
        }

        return [.. inputs, .. others];
    }
}
