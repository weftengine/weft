using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Assets;

namespace Weft.Content.Animation;

/// <summary>
/// Makes a version 1 animation graph one of version 2. Version 1 had its states, transitions and events as texts in the properties of the <c>state.machine</c> node, and parameters that were never declared: version 2 has elements for
/// them (<see cref="GraphDocument"/>). The graph plays as it did. The compiler does it to what it is given, and the editor when it opens a file, so a file is version 2 once it is saved.
/// </summary>
public static class AnimationGraphUpgrade
{
    /// <summary>The version of the format whose graphs need nothing.</summary>
    public const int Current = 2;

    private const float StateSpacingX = 260f;
    private const float StateSpacingY = 150f;
    private const int StatesInARow = 4;

    private sealed record StateText(string Name, string Clip, bool Loop, float Speed);

    private sealed record TransitionText(string From, string To, string Parameter, TransitionCompare Compare, float Value, float Duration);

    private sealed record EventText(string Clip, float Time, string Name);

    /// <summary><paramref name="document"/> as version 2: the same one when it is that already.</summary>
    /// <param name="document">An animation graph.</param>
    /// <param name="problems">Where what cannot be read of the texts goes, when it is asked for. It is left out of the graph.</param>
    public static GraphDocument Upgrade(GraphDocument document, ICollection<AnimationGraphProblem>? problems = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Version >= Current || document.Format != AssetFormats.AnimationGraph)
        {
            return document;
        }

        var found = new List<AnimationGraphProblem>();
        var parameters = new List<GraphParameter>(document.Parameters);
        void Declare(string name, string value = "")
        {
            if (name.Length > 0 && !parameters.Exists(p => p.Name == name))
            {
                parameters.Add(new GraphParameter(name, GraphParameterType.Number, value));
            }
        }

        // A blend whose parameter nobody had set had its own weight.
        foreach (GraphNode node in document.Nodes)
        {
            if (node.FindProperty("param") is { Value.Length: > 0 } param)
            {
                Declare(param.Value, node.Type switch
                {
                    "blend.lerp" => node.FindProperty("weight")?.Value is { Length: > 0 } weight ? weight : "0.5",
                    "blend.additive" => node.FindProperty("weight")?.Value is { Length: > 0 } weight ? weight : "1",
                    _ => "",
                });
            }
        }

        GraphNode[] nodes = [.. document.Nodes.Select(node => node.Type == AnimationGraphRegistry.Machine && node.FindProperty("states") is not null ? Machine(node, name => Declare(name), found) : node)];
        foreach (AnimationGraphProblem problem in found)
        {
            problems?.Add(problem);
        }

        return document with { Version = Current, Nodes = nodes, Parameters = parameters };
    }

    private static GraphNode Machine(GraphNode node, Action<string> declare, List<AnimationGraphProblem> problems)
    {
        string Text(string name) => node.FindProperty(name)?.Value ?? "";
        List<StateText> states = ParseStates(Text("states"), node.Id, problems);
        List<TransitionText> rules = ParseTransitions(Text("transitions"), node.Id, problems);
        List<EventText> events = ParseEvents(Text("events"), node.Id, problems);

        var taken = new HashSet<string>(StringComparer.Ordinal) { AnyId };
        string[] ids = [.. states.Select(state => IdFor(state.Name, taken))];
        var nodes = new List<GraphNode>(states.Count + 1);
        for (int i = 0; i < states.Count; i++)
        {
            StateText state = states[i];
            nodes.Add(new GraphNode(ids[i], AnimationGraphRegistry.State, i % StatesInARow * StateSpacingX, i / StatesInARow * StateSpacingY, [],
            [
                GraphProperty.Text("name", state.Name),
                ClipProperty(state.Clip),
                GraphProperty.Text("loop", state.Loop ? "true" : "false"),
                GraphProperty.Text("speed", state.Speed.ToString("R", CultureInfo.InvariantCulture)),
            ])
            {
                Events = [.. events.Where(e => IsOf(e.Clip, state.Clip)).Select(e => new GraphEvent(e.Name, GraphEventMoment.Time, e.Time))],
            });
        }

        // A rule that named a state there was none of did nothing, and neither did one from a state to itself.
        var transitions = new List<GraphTransition>(rules.Count);
        foreach (TransitionText rule in rules)
        {
            declare(rule.Parameter);
            int from = states.FindIndex(state => state.Name == rule.From);
            int to = states.FindIndex(state => state.Name == rule.To);
            if (to >= 0 && from != to && (from >= 0 || rule.From == "*"))
            {
                transitions.Add(new GraphTransition(from >= 0 && rule.From != "*" ? ids[from] : AnyId, ids[to])
                {
                    Duration = Math.Min(rule.Duration, GraphDocument.MaxSeconds),
                    Conditions = [new GraphCondition(rule.Parameter, rule.Compare, rule.Value.ToString("R", CultureInfo.InvariantCulture))],
                });
            }
        }

        if (transitions.Exists(static transition => transition.From == AnyId))
        {
            nodes.Add(new GraphNode(AnyId, AnimationGraphRegistry.AnyState, 0f, -StateSpacingY));
        }

        int first = Math.Max(0, states.FindIndex(state => state.Name == Text("defaultState")));
        return node with
        {
            Properties = [GraphProperty.Text("default", states.Count > 0 ? ids[first] : "")],
            Inner = new GraphDocument { Format = AssetFormats.AnimationGraph, Version = Current, Nodes = nodes, Transitions = transitions },
        };
    }

    private const string AnyId = "any";

    // A clip of another file is a reference, which a move of the file rewrites.
    private static GraphProperty ClipProperty(string clip) =>
        VfsPath.IsVirtual(clip) && AssetRef.TryParse(clip, out AssetRef reference) && reference.ToString() == clip ? GraphProperty.Asset("clip", reference) : GraphProperty.Text("clip", clip);

    // An event was for a clip by the name in the texts, or by its own name in its file. A file named alone is its first clip, whose name is not known here.
    private static bool IsOf(string eventClip, string stateClip) =>
        eventClip == stateClip || (VfsPath.IsVirtual(stateClip) && !VfsPath.IsVirtual(eventClip) && (!AssetPart.TrySplit(stateClip, out _, out string part) || part == eventClip));

    // The name of a state as an id: what an id may not have becomes an underscore.
    private static string IdFor(string name, HashSet<string> taken)
    {
        var id = new StringBuilder();
        foreach (char c in name.Length > 48 ? name[..48] : name)
        {
            id.Append(char.IsAsciiLetterOrDigit(c) || ((c is '-' or '.') && id.Length > 0) ? c : '_');
        }

        string stem = id.Length == 0 ? "state" : id.ToString();
        string result = stem;
        for (int i = 2; !taken.Add(result); i++)
        {
            result = $"{stem}{i}";
        }

        return result;
    }

    private static List<StateText> ParseStates(string text, string nodeId, List<AnimationGraphProblem> problems)
    {
        var list = new List<StateText>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return list;
        }

        foreach (string raw in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = SplitState(raw);
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1]))
            {
                problems.Add(new AnimationGraphProblem(nodeId, $"invalid state '{raw}' (expected 'name:clip[:loop[:speed]]')."));
                continue;
            }

            bool loop = parts.Length < 3 || !bool.TryParse(parts[2], out bool parsedLoop) || parsedLoop;
            float speed = 1f;
            if (parts.Length >= 4 && !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out speed))
            {
                problems.Add(new AnimationGraphProblem(nodeId, $"invalid speed in state '{raw}'."));
                continue;
            }

            list.Add(new StateText(parts[0], parts[1], loop, speed));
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

    private static List<TransitionText> ParseTransitions(string text, string nodeId, List<AnimationGraphProblem> problems)
    {
        var list = new List<TransitionText>();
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
                problems.Add(new AnimationGraphProblem(nodeId, $"invalid transition '{raw}' (expected 'from->to:param op value[:duration]')."));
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
                    problems.Add(new AnimationGraphProblem(nodeId, $"invalid duration in transition '{raw}'."));
                    continue;
                }

                rest = rest[..durColon].Trim();
            }

            if (!TryParseCondition(rest, out string param, out TransitionCompare cmp, out float value))
            {
                problems.Add(new AnimationGraphProblem(nodeId, $"invalid condition '{rest}' in transition '{raw}'."));
                continue;
            }

            list.Add(new TransitionText(from, to, param, cmp, value, MathF.Max(duration, 0f)));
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

    private static List<EventText> ParseEvents(string text, string nodeId, List<AnimationGraphProblem> problems)
    {
        var list = new List<EventText>();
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
                problems.Add(new AnimationGraphProblem(nodeId, $"invalid event '{raw}' (expected 'clip@time:eventName')."));
                continue;
            }

            string clip = raw[..at].Trim();
            string timeStr = raw[(at + 1)..colon].Trim();
            string evtName = raw[(colon + 1)..].Trim();
            if (!float.TryParse(timeStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float time) || time < 0f)
            {
                problems.Add(new AnimationGraphProblem(nodeId, $"invalid time in event '{raw}'."));
                continue;
            }

            list.Add(new EventText(clip, time, evtName));
        }

        return list;
    }
}
