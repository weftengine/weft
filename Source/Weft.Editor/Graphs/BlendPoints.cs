using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>The points of the inputs of a blend over two parameters, as its editor shows them: one for each input pin.</summary>
public static class BlendPoints
{
    /// <summary>The name of the property they are in.</summary>
    public const string Property = "points";

    // Where poses go that have no point yet: the stand in the middle, the four sides, the corners.
    private static readonly Vector2[] s_places = [Vector2.Zero, new(0f, 1f), new(0f, -1f), new(1f, 0f), new(-1f, 0f), new(1f, 1f), new(-1f, 1f), new(1f, -1f), new(-1f, -1f)];

    /// <summary>
    /// Those of <paramref name="node"/>, one for each input pin. An input whose point the file has not has one where there is none: as far out as the others are. With <paramref name="linked"/>, the names of the inputs that
    /// have a link, so has one that is where another is: those that are linked stay before the free ones.
    /// </summary>
    public static Vector2[] Of(GraphNode node, IReadOnlySet<string>? linked = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        string[] parts = (node.FindProperty(Property)?.Value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        GraphPin[] inputs = [.. node.Pins.Where(static pin => pin.Direction == GraphPinDirection.In)];
        var points = new Vector2?[inputs.Length];
        var taken = new HashSet<Vector2>();
        foreach (int i in Enumerable.Range(0, inputs.Length).OrderBy(i => linked?.Contains(inputs[i].Name) == true ? 0 : 1))
        {
            points[i] = i < parts.Length && Read(parts[i]) is { } point && (taken.Add(point) || linked is null) ? point : null;
        }

        Vector2 size = taken.Aggregate(Vector2.Zero, static (most, point) => Vector2.Max(most, Vector2.Abs(point)));
        size = new Vector2(size.X > 0f ? size.X : size.Y > 0f ? size.Y : 1f, size.Y > 0f ? size.Y : size.X > 0f ? size.X : 1f);
        for (int i = 0; i < points.Length; i++)
        {
            points[i] ??= Enumerable.Range(1, inputs.Length + 1).SelectMany(ring => s_places.Select(place => place * size * ring)).First(taken.Add);
        }

        return [.. points.Select(static point => point!.Value)];
    }

    /// <summary>The property that holds <paramref name="points"/>.</summary>
    public static GraphProperty ToProperty(IEnumerable<Vector2> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        return GraphProperty.Text(Property, string.Join(", ", points.Select(static point => $"{AnimationGraphText.Number(point.X)} {AnimationGraphText.Number(point.Y)}")));
    }

    private static Vector2? Read(string text) =>
        text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is [var x, var y] && Number(x) is { } across && Number(y) is { } up ? new Vector2(across, up) : null;

    private static float? Number(string text) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value) ? value : null;
}
