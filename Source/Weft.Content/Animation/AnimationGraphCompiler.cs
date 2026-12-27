using System;
using System.Collections.Generic;
using System.Globalization;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;

namespace Weft.Content.Animation;

/// <summary>Comparison operator for a state-machine transition condition.</summary>
public enum TransitionCompare : byte
{
    /// <summary>Parameter &gt; Value.</summary>
    Greater = 0,

    /// <summary>Parameter &gt;= Value.</summary>
    GreaterOrEqual = 1,

    /// <summary>Parameter &lt; Value.</summary>
    Less = 2,

    /// <summary>Parameter &lt;= Value.</summary>
    LessOrEqual = 3,

    /// <summary>Parameter == Value (within 1e-4).</summary>
    Equal = 4,

    /// <summary>Parameter != Value.</summary>
    NotEqual = 5,
}

/// <summary>One state inside a <c>state.machine</c> node.</summary>
/// <param name="Name">The state's name.</param>
/// <param name="ClipName">The clip it plays: the name of one of the model's, or one of another file, <c>res://anims/walk.glb#Walk</c>.</param>
/// <param name="Loop">Whether the clip starts again at its end.</param>
/// <param name="Speed">The clip's speed.</param>
public sealed record AnimationStateDef(string Name, string ClipName, bool Loop, float Speed);

/// <summary>One transition rule inside a <c>state.machine</c> node.</summary>
public sealed record AnimationTransitionDef(
    string FromState,
    string ToState,
    string ParamName,
    TransitionCompare Compare,
    float Value,
    float Duration);

/// <summary>An animation event triggered when a clip crosses <see cref="Time"/> seconds.</summary>
public sealed record AnimationEventDef(string ClipName, float Time, string EventName);

/// <summary>A topologically sorted node inside a <see cref="CompiledAnimationGraph"/>.</summary>
public sealed record CompiledAnimNode(
    string Id,
    string Type,
    int[] InputNodeIndices,
    IReadOnlyDictionary<string, string> Properties,
    float[] Thresholds,
    IReadOnlyList<AnimationStateDef> States,
    IReadOnlyList<AnimationTransitionDef> Transitions,
    IReadOnlyList<AnimationEventDef> Events);

/// <summary>Compiled, topologically sorted animation graph ready for runtime evaluation.</summary>
public sealed class CompiledAnimationGraph(IReadOnlyList<CompiledAnimNode> nodes, int outputNodeIndex)
{
    /// <summary>Topologically sorted reachable nodes (dependencies before consumers).</summary>
    public IReadOnlyList<CompiledAnimNode> Nodes { get; } = nodes;

    /// <summary>Index of the <c>output.pose</c> node in <see cref="Nodes"/>.</summary>
    public int OutputNodeIndex { get; } = outputNodeIndex;
}

/// <summary>Result of compiling an animation <see cref="GraphDocument"/>.</summary>
public sealed class AnimationGraphCompileResult(CompiledAnimationGraph? graph, IReadOnlyList<string> diagnostics)
{
    /// <summary>Compiled graph, or <c>null</c> if compilation failed.</summary>
    public CompiledAnimationGraph? Graph { get; } = graph;

    /// <summary>Validation errors and warnings.</summary>
    public IReadOnlyList<string> Diagnostics { get; } = diagnostics;

    /// <summary>True when compilation succeeded with no errors.</summary>
    public bool Success => Graph is not null && Diagnostics.Count == 0;
}

/// <summary>Compiles a <see cref="GraphDocument"/> of kind <c>"animation"</c> into a <see cref="CompiledAnimationGraph"/>.</summary>
public static class AnimationGraphCompiler
{
    /// <summary>Validates and compiles <paramref name="document"/>.</summary>
    public static AnimationGraphCompileResult Compile(GraphDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var diagnostics = new List<string>();

        if (document.Format != AssetFormats.AnimationGraph)
        {
            diagnostics.Add($"Expected an animation graph ({AssetFormats.AnimationGraph.Extension}), got {document.Format.Label.ToLowerInvariant()} ({document.Format.Extension}).");
            return new AnimationGraphCompileResult(null, diagnostics);
        }

        if (document.HasCycle())
        {
            diagnostics.Add("Animation graph contains a cycle.");
            return new AnimationGraphCompileResult(null, diagnostics);
        }

        GraphNode? outputNode = null;
        foreach (GraphNode node in document.Nodes)
        {
            if (node.Type == "output.pose")
            {
                if (outputNode is not null)
                {
                    diagnostics.Add("Animation graph must have exactly one 'output.pose' node.");
                    return new AnimationGraphCompileResult(null, diagnostics);
                }

                outputNode = node;
            }
        }

        if (outputNode is null)
        {
            diagnostics.Add("Animation graph is missing an 'output.pose' node.");
            return new AnimationGraphCompileResult(null, diagnostics);
        }

        var incoming = new Dictionary<(string NodeId, string PinName), string>();
        foreach (GraphLink link in document.Links)
        {
            incoming[(link.ToNode, link.ToPin)] = link.FromNode;
        }

        var order = new List<GraphNode>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(GraphNode node)
        {
            if (!visited.Add(node.Id))
            {
                return;
            }

            foreach (GraphPin pin in node.Pins)
            {
                if (pin.Direction == GraphPinDirection.In
                    && incoming.TryGetValue((node.Id, pin.Name), out string? fromId)
                    && document.FindNode(fromId) is { } fromNode)
                {
                    Visit(fromNode);
                }
            }

            order.Add(node);
        }

        Visit(outputNode);

        var indexById = new Dictionary<string, int>(order.Count, StringComparer.Ordinal);
        for (int i = 0; i < order.Count; i++)
        {
            indexById[order[i].Id] = i;
        }

        var compiled = new List<CompiledAnimNode>(order.Count);
        for (int i = 0; i < order.Count; i++)
        {
            GraphNode node = order[i];
            if (AnimationGraphRegistry.Find(node.Type) is null)
            {
                diagnostics.Add($"Node '{node.Id}' has unknown type '{node.Type}'.");
                continue;
            }

            var props = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (GraphProperty p in node.Properties)
            {
                props[p.Name] = p.Value;
            }

            var inputPins = new List<GraphPin>();
            foreach (GraphPin pin in node.Pins)
            {
                if (pin.Direction == GraphPinDirection.In)
                {
                    inputPins.Add(pin);
                }
            }

            var inputIndices = new int[inputPins.Count];
            for (int p = 0; p < inputPins.Count; p++)
            {
                inputIndices[p] = incoming.TryGetValue((node.Id, inputPins[p].Name), out string? fromId)
                    && indexById.TryGetValue(fromId, out int idx)
                    ? idx
                    : -1;
            }

            float[] thresholds = props.TryGetValue("thresholds", out string? threshText)
                ? ParseThresholds(threshText, node.Id, diagnostics)
                : [];
            IReadOnlyList<AnimationStateDef> states = props.TryGetValue("states", out string? statesText)
                ? ParseStates(statesText, node.Id, diagnostics)
                : [];
            IReadOnlyList<AnimationTransitionDef> transitions = props.TryGetValue("transitions", out string? transText)
                ? ParseTransitions(transText, node.Id, diagnostics)
                : [];
            IReadOnlyList<AnimationEventDef> events = props.TryGetValue("events", out string? eventsText)
                ? ParseEvents(eventsText, node.Id, diagnostics)
                : [];

            compiled.Add(new CompiledAnimNode(node.Id, node.Type, inputIndices, props, thresholds, states, transitions, events));
        }

        if (diagnostics.Count > 0)
        {
            return new AnimationGraphCompileResult(null, diagnostics);
        }

        return new AnimationGraphCompileResult(new CompiledAnimationGraph(compiled, compiled.Count - 1), diagnostics);
    }

    private static float[] ParseThresholds(string text, string nodeId, List<string> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string[] parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var result = new float[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]))
            {
                diagnostics.Add($"Node '{nodeId}': invalid threshold '{parts[i]}'.");
            }
        }

        return result;
    }

    private static List<AnimationStateDef> ParseStates(string text, string nodeId, List<string> diagnostics)
    {
        var list = new List<AnimationStateDef>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return list;
        }

        foreach (string raw in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = SplitState(raw);
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1]))
            {
                diagnostics.Add($"Node '{nodeId}': invalid state '{raw}' (expected 'name:clip[:loop[:speed]]').");
                continue;
            }

            bool loop = parts.Length < 3 || !bool.TryParse(parts[2], out bool parsedLoop) || parsedLoop;
            float speed = 1f;
            if (parts.Length >= 4 && !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out speed))
            {
                diagnostics.Add($"Node '{nodeId}': invalid speed in state '{raw}'.");
                continue;
            }

            list.Add(new AnimationStateDef(parts[0], parts[1], loop, speed));
        }

        return list;
    }

    // name:clip[:loop[:speed]]. A clip of another file (res://anims/walk.glb#Walk) has a colon of its own, and may have more: what follows it is taken off the end.
    private static string[] SplitState(string raw)
    {
        string[] parts = raw.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length < 3 || !VfsPath.IsVirtual(raw[(raw.IndexOf(':') + 1)..].Trim()))
        {
            return parts;
        }

        int options = bool.TryParse(parts[^1], out _) ? 1 : bool.TryParse(parts[^2], out _) ? 2 : 0;
        string clip = raw[(raw.IndexOf(':') + 1)..];
        for (int i = 0; i < options; i++)
        {
            clip = clip[..clip.LastIndexOf(':')];
        }

        return [parts[0], clip.Trim(), .. parts[^options..]];
    }

    private static List<AnimationTransitionDef> ParseTransitions(string text, string nodeId, List<string> diagnostics)
    {
        var list = new List<AnimationTransitionDef>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return list;
        }

        foreach (string raw in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int arrow = raw.IndexOf("->", StringComparison.Ordinal);
            int colon = arrow >= 0 ? raw.IndexOf(':', arrow + 2) : -1;
            if (arrow <= 0 || colon <= arrow + 2)
            {
                diagnostics.Add($"Node '{nodeId}': invalid transition '{raw}' (expected 'from->to:param op value[:duration]').");
                continue;
            }

            string from = raw[..arrow].Trim();
            string to = raw[(arrow + 2)..colon].Trim();
            string rest = raw[(colon + 1)..].Trim();

            float duration = 0.2f;
            int durColon = rest.LastIndexOf(':');
            if (durColon > 0)
            {
                if (!float.TryParse(rest[(durColon + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out duration))
                {
                    diagnostics.Add($"Node '{nodeId}': invalid duration in transition '{raw}'.");
                    continue;
                }

                rest = rest[..durColon].Trim();
            }

            if (!TryParseCondition(rest, out string param, out TransitionCompare cmp, out float value))
            {
                diagnostics.Add($"Node '{nodeId}': invalid condition '{rest}' in transition '{raw}'.");
                continue;
            }

            list.Add(new AnimationTransitionDef(from, to, param, cmp, value, MathF.Max(duration, 0f)));
        }

        return list;
    }

    private static bool TryParseCondition(string expr, out string param, out TransitionCompare cmp, out float value)
    {
        param = string.Empty;
        cmp = TransitionCompare.Greater;
        value = 0f;

        (string Op, TransitionCompare Kind)[] ops =
        [
            (">=", TransitionCompare.GreaterOrEqual),
            ("<=", TransitionCompare.LessOrEqual),
            ("==", TransitionCompare.Equal),
            ("!=", TransitionCompare.NotEqual),
            (">", TransitionCompare.Greater),
            ("<", TransitionCompare.Less),
        ];

        foreach ((string op, TransitionCompare kind) in ops)
        {
            int idx = expr.IndexOf(op, StringComparison.Ordinal);
            if (idx > 0)
            {
                param = expr[..idx].Trim();
                cmp = kind;
                return float.TryParse(expr[(idx + op.Length)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            }
        }

        return false;
    }

    private static List<AnimationEventDef> ParseEvents(string text, string nodeId, List<string> diagnostics)
    {
        var list = new List<AnimationEventDef>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return list;
        }

        foreach (string raw in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int at = VfsPath.IsVirtual(raw) ? raw.LastIndexOf('@') : raw.IndexOf('@'); // a path may have one
            int colon = at > 0 ? raw.IndexOf(':', at + 1) : -1;
            if (at <= 0 || colon <= at + 1 || colon >= raw.Length - 1)
            {
                diagnostics.Add($"Node '{nodeId}': invalid event '{raw}' (expected 'clip@time:eventName').");
                continue;
            }

            string clip = raw[..at].Trim();
            string timeStr = raw[(at + 1)..colon].Trim();
            string evtName = raw[(colon + 1)..].Trim();
            if (!float.TryParse(timeStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float time) || time < 0f)
            {
                diagnostics.Add($"Node '{nodeId}': invalid time in event '{raw}'.");
                continue;
            }

            list.Add(new AnimationEventDef(clip, time, evtName));
        }

        return list;
    }
}
