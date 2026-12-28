using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>The values of the parameter at which each input of a blend along one parameter plays alone, as its editor shows them: one for each input pin.</summary>
public static class BlendThresholds
{
    /// <summary>The name of the property they are in.</summary>
    public const string Property = "thresholds";

    /// <summary>Those of <paramref name="node"/>, one for each input pin: where the file has too few, or something that is no number, they go on by the last step.</summary>
    public static float[] Of(GraphNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        string[] parts = (node.FindProperty(Property)?.Value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var values = new float[node.Pins.Count(static pin => pin.Direction == GraphPinDirection.In)];
        for (int i = 0; i < values.Length; i++)
        {
            float step = i > 1 && values[i - 1] > values[i - 2] ? values[i - 1] - values[i - 2] : 1f;
            values[i] = i < parts.Length && float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value) ? value : i == 0 ? 0f : values[i - 1] + step;
        }

        return values;
    }

    /// <summary>The property that holds <paramref name="values"/>.</summary>
    public static GraphProperty ToProperty(IEnumerable<float> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return GraphProperty.Text(Property, string.Join(',', values.Select(AnimationGraphText.Number)));
    }
}
