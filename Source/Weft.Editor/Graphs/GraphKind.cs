using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Materials;

namespace Weft.Editor.Graphs;

/// <summary>One type of node a graph editor can add: what it is called, where the menu lists it and the pins it starts with.</summary>
/// <param name="Type">The node type, as the graph file writes it (<c>math.add</c>).</param>
/// <param name="Title">The name the editor shows.</param>
/// <param name="Category">The menu category, which also gives the node its colour and icon.</param>
/// <param name="Pins">The pins of a new node of this type.</param>
/// <param name="Unique">Whether a graph has at most one (the output node): the menus stop offering it once there is one.</param>
public sealed record GraphNodeKind(string Type, string Title, string Category, IReadOnlyList<GraphPin> Pins, bool Unique);

/// <summary>
/// What a graph editor needs to know about the kind of graph it edits (a visual shader or an animation graph): the node types it can add, and how a new node is made. The registries of the formats own
/// this (<see cref="MaterialGraphRegistry"/>, <see cref="AnimationGraphRegistry"/>); this is the common face of them for the canvas, so that one canvas draws both.
/// </summary>
public sealed class GraphKind
{
    private readonly Dictionary<string, GraphNodeKind> _byType;

    private GraphKind(IReadOnlyList<GraphNodeKind> nodes, Func<string, string, float, float, GraphNode> create)
    {
        Nodes = nodes;
        Create = create;
        _byType = nodes.ToDictionary(n => n.Type, StringComparer.Ordinal);
    }

    /// <summary>Every node type, in the order the registry lists them.</summary>
    public IReadOnlyList<GraphNodeKind> Nodes { get; }

    /// <summary>Makes a node (id, type, x, y) with the pins and the properties of its type.</summary>
    public Func<string, string, float, float, GraphNode> Create { get; }

    /// <summary>The visual shader's node types.</summary>
    public static GraphKind Material { get; } = new(
        [.. MaterialGraphRegistry.All.Select(d => new GraphNodeKind(d.Type, d.Label, d.Category, MaterialGraphRegistry.CreateNode("kind", d.Type).Pins, d.Type == MaterialGraphRegistry.SurfaceOutput))],
        MaterialGraphRegistry.CreateNode);

    /// <summary>The animation graph's node types.</summary>
    public static GraphKind Animation { get; } = new(
        [.. AnimationGraphRegistry.All.Select(d => new GraphNodeKind(d.Type, d.DisplayName, d.Category, AnimationGraphRegistry.CreateNode("kind", d.Type, 0f, 0f).Pins, d.Type == "output.pose"))],
        AnimationGraphRegistry.CreateNode);

    /// <summary>What is in a state machine of an animation graph: states, which transitions go between.</summary>
    public static GraphKind Machine { get; } = new(
        [.. AnimationGraphRegistry.MachineNodes.Select(d => new GraphNodeKind(d.Type, d.DisplayName, d.Category, [], d.Type == AnimationGraphRegistry.AnyState))],
        AnimationGraphRegistry.CreateNode);

    /// <summary>The kind of graph that <paramref name="format"/> is.</summary>
    public static GraphKind For(AssetFormat format) => format == AssetFormats.AnimationGraph ? Animation : Material;

    /// <summary>The node type called <paramref name="type"/>, or null.</summary>
    public GraphNodeKind? Find(string type) => _byType.TryGetValue(type, out GraphNodeKind? kind) ? kind : null;

    /// <summary>
    /// The node types that can be added to <paramref name="document"/> (the single ones that it has already are left out) and, when <paramref name="anchor"/> is a pin a link is being dragged from, that have a pin it fits.
    /// </summary>
    public IEnumerable<GraphNodeKind> Addable(GraphDocument document, GraphPin? anchor = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        foreach (GraphNodeKind kind in Nodes)
        {
            if (kind.Unique && document.Nodes.Any(n => n.Type == kind.Type))
            {
                continue;
            }

            if (anchor is null || GraphLinking.HasCompatiblePin(kind.Pins, anchor))
            {
                yield return kind;
            }
        }
    }
}
