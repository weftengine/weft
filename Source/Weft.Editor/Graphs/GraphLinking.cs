using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>
/// The rules of the links an editor makes for the author: which pins fit, which pin a link dropped on a node goes to, and which node a compile message is about. Pure: no ImGui, no files.
/// </summary>
public static partial class GraphLinking
{
    private static readonly HashSet<string> s_numbers = new(StringComparer.Ordinal) { "float", "vec2", "vec3", "vec4" };

    [GeneratedRegex(@"'([A-Za-z0-9_][A-Za-z0-9_.\-]{0,63})'", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Quoted();

    /// <summary>
    /// Whether a link may join pins of types <paramref name="a"/> and <paramref name="b"/> as far as the editor offers it on its own: the same type, a pin with no type, or two numbers (a visual shader converts a
    /// <c>float</c>, <c>vec2</c>, <c>vec3</c> or <c>vec4</c> into another). The author can still link two pins by hand: the graph does not compare types.
    /// </summary>
    public static bool Compatible(string a, string b) =>
        a.Length == 0 || b.Length == 0 || string.Equals(a, b, StringComparison.Ordinal) || (s_numbers.Contains(a) && s_numbers.Contains(b));

    /// <summary>
    /// The pin of <paramref name="node"/> a link that starts at <paramref name="anchor"/> (a pin of another node) ends at: among the pins that face the other way, the first of the same type that has no link yet, then the
    /// first that fits (<see cref="Compatible"/>) and has none, then the first of the same type, then the first that fits. Null when there is none.
    /// </summary>
    public static GraphPin? FirstCompatiblePin(GraphDocument document, GraphNode node, GraphPin anchor)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(anchor);
        GraphPinDirection wanted = anchor.Direction == GraphPinDirection.Out ? GraphPinDirection.In : GraphPinDirection.Out;
        GraphPin? exactFree = null;
        GraphPin? fitFree = null;
        GraphPin? exact = null;
        GraphPin? fit = null;
        foreach (GraphPin pin in node.Pins)
        {
            if (pin.Direction != wanted || !Compatible(anchor.Type, pin.Type))
            {
                continue;
            }

            bool same = string.Equals(pin.Type, anchor.Type, StringComparison.Ordinal);
            bool free = wanted == GraphPinDirection.Out || !HasLink(document, node.Id, pin);
            fit ??= pin;
            fitFree ??= free ? pin : null;
            exact ??= same ? pin : null;
            exactFree ??= same && free ? pin : null;
        }

        return exactFree ?? fitFree ?? exact ?? fit;
    }

    /// <summary>Whether <paramref name="pins"/> (the pins of a node type) have one that a link from <paramref name="anchor"/> could end at: a pin that faces the other way and fits.</summary>
    public static bool HasCompatiblePin(IReadOnlyList<GraphPin> pins, GraphPin anchor)
    {
        ArgumentNullException.ThrowIfNull(pins);
        ArgumentNullException.ThrowIfNull(anchor);
        GraphPinDirection wanted = anchor.Direction == GraphPinDirection.Out ? GraphPinDirection.In : GraphPinDirection.Out;
        foreach (GraphPin pin in pins)
        {
            if (pin.Direction == wanted && Compatible(anchor.Type, pin.Type))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The node a compile message is about: the first of the names in single quotes in <paramref name="message"/> that is the id of a node of <paramref name="document"/>, or null.</summary>
    public static string? NodeNamedIn(GraphDocument document, string message)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(message);
        try
        {
            foreach (Match match in Quoted().Matches(message))
            {
                if (document.FindNode(match.Groups[1].Value) is { } node)
                {
                    return node.Id;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return null;
    }

    private static bool HasLink(GraphDocument document, string nodeId, GraphPin pin)
    {
        foreach (GraphLink link in document.Links)
        {
            if (pin.Direction == GraphPinDirection.In ? link.ToNode == nodeId && link.ToPin == pin.Name : link.FromNode == nodeId && link.FromPin == pin.Name)
            {
                return true;
            }
        }

        return false;
    }
}
