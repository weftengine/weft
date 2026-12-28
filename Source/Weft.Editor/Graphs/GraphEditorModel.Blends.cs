using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

public sealed partial class GraphEditorModel
{
    /// <summary>The inputs of <paramref name="node"/> that are linked, and the nodes that feed them, in the order of the pins. <c>Index</c> counts the free ones too.</summary>
    public IReadOnlyList<(int Index, GraphPin Pin, GraphNode Source)> FedInputs(GraphNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return
        [
            .. node.Pins.Where(static pin => pin.Direction == GraphPinDirection.In)
                .Select((pin, index) => (index, pin, Document.Links.FirstOrDefault(l => l.ToNode == node.Id && l.ToPin == pin.Name) is { } link ? Document.FindNode(link.FromNode) : null))
                .Where(static input => input.Item3 is not null)
                .Select(static input => (input.index, input.pin, input.Item3!)),
        ];
    }

    /// <summary>Moves the point of the input number <paramref name="index"/> of a blend over two parameters. The moves of one drag are one undo step.</summary>
    public void SetBlendPoint(string nodeId, int index, Vector2 point)
    {
        if (Document.FindNode(nodeId) is { Type: AnimationGraphRegistry.Blend2D } node && BlendPoints.Of(node) is var points && index >= 0 && index < points.Length && points[index] != point)
        {
            points[index] = point;
            SetProperty(nodeId, BlendPoints.ToProperty(points), merge: true);
        }
    }

    /// <summary>
    /// Adds a node that plays <paramref name="clip"/> beside a blend over two parameters and links it, at <paramref name="point"/> of its plane, as one undo step: what a clip that is dropped on the plane does.
    /// </summary>
    /// <returns>The new node, or null when nothing was added: the graph is read-only, there is no such blend, or it has no free input.</returns>
    public GraphNode? AddBlendClip(string blendId, GraphProperty clip, Vector2 point)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (ReadOnly || Document.FindNode(blendId) is not { Type: AnimationGraphRegistry.Blend2D } blend)
        {
            return null;
        }

        IReadOnlyList<(int Index, GraphPin Pin, GraphNode Source)> fed = FedInputs(blend);
        GraphPin[] inputs = [.. blend.Pins.Where(static pin => pin.Direction == GraphPinDirection.In)];
        int free = Array.FindIndex(inputs, pin => !fed.Any(input => input.Pin == pin));
        if (free < 0)
        {
            return null;
        }

        // Under those that are there already, or on the left of the blend when it is the first.
        float x = fed.Count > 0 ? fed.Min(static input => input.Source.X) : blend.X - 300f;
        float y = fed.Count > 0 ? fed.Max(static input => input.Source.Y) + 120f : blend.Y;
        GraphNode node = NewNode(AnimationGraphRegistry.Clip, x, y);
        node = node with { Properties = [.. node.Properties.Where(property => property.Name != clip.Name), clip] };
        Vector2[] points = BlendPoints.Of(blend);
        points[free] = point;
        blend = blend with { Properties = [.. blend.Properties.Where(static property => property.Name != BlendPoints.Property), BlendPoints.ToProperty(points)] };
        PushMutation(Document with
        {
            Nodes = [.. Document.Nodes.Select(other => other.Id == blendId ? blend : other), node],
            Links = [.. Document.Links, new GraphLink(node.Id, "out", blendId, inputs[free].Name)],
        });
        return node;
    }
}
