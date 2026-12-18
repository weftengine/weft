using System;
using System.Collections.Generic;

namespace Weft.Editor.Graphs;

/// <summary>
/// Turns the dragging of nodes on a graph canvas into one undo step. The canvas moves the nodes by itself while the mouse button is down; the model is told where they ended up when it is released,
/// for all the nodes dragged together, and not at all when nothing moved (a click).
/// </summary>
public static class GraphNodeDrag
{
    /// <summary>How far, in canvas units, a node has to be from where the model has it to count as moved (smaller differences are the canvas's rounding).</summary>
    public const float MinimumDistance = 0.5f;

    /// <summary>
    /// Called every frame with where the canvas has each node. While <paramref name="mouseDown"/> the model is left alone; once the button is up, the nodes that are not where the model has them are moved there in one step.
    /// </summary>
    /// <param name="model">The graph being edited.</param>
    /// <param name="positions">The id of each node on the canvas and its place there.</param>
    /// <param name="mouseDown">Whether the mouse button that drags nodes is down.</param>
    /// <returns>True when the model was changed.</returns>
    public static bool Settle(GraphEditorModel model, IEnumerable<(string NodeId, float X, float Y)> positions, bool mouseDown)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(positions);
        if (mouseDown)
        {
            return false;
        }

        var moves = new List<(string NodeId, float X, float Y)>();
        foreach ((string nodeId, float x, float y) in positions)
        {
            if (model.Document.FindNode(nodeId) is { } node && (MathF.Abs(node.X - x) > MinimumDistance || MathF.Abs(node.Y - y) > MinimumDistance))
            {
                moves.Add((nodeId, x, y));
            }
        }

        return moves.Count > 0 && model.MoveNodes(moves);
    }
}
