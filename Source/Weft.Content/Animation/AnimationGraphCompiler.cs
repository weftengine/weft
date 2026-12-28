using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.Graphs;

namespace Weft.Content.Animation;

/// <summary>Compiles an animation graph (<see cref="GraphDocument"/>, <c>.wagh</c>) into a <see cref="CompiledAnimationGraph"/>, all its levels into one list of nodes, and says what is wrong with it and where.</summary>
public static class AnimationGraphCompiler
{
    /// <summary>How long a chain of nodes that feed each other may be, through the graphs inside nodes too.</summary>
    public const int MaxChain = 256;

    private sealed class Work(IReadOnlyDictionary<string, int> parameterIndices, IReadOnlyList<AnimationParameterDef> parameters, bool strict)
    {
        public readonly List<CompiledAnimNode> Nodes = [];
        public readonly List<int> Depths = [];
        public readonly List<AnimationGraphProblem> Problems = [];
        public readonly IReadOnlyDictionary<string, int> ParameterIndices = parameterIndices;
        public readonly IReadOnlyList<AnimationParameterDef> Parameters = parameters;

        /// <summary>Whether a text that should be a number and is not is a problem: version 1 took the usual value.</summary>
        public readonly bool Strict = strict;

        public int Add(CompiledAnimNode node, int depth)
        {
            Nodes.Add(node);
            Depths.Add(depth);
            return Nodes.Count - 1;
        }

        public int DepthOf(int node) => node < 0 ? 0 : Depths[node];
    }

    /// <summary>Validates and compiles <paramref name="document"/>, of any version.</summary>
    public static AnimationGraphCompileResult Compile(GraphDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Format != AssetFormats.AnimationGraph)
        {
            return new AnimationGraphCompileResult(null, [new AnimationGraphProblem("", $"Expected an animation graph ({AssetFormats.AnimationGraph.Extension}), got {document.Format.Label.ToLowerInvariant()} ({document.Format.Extension}).")]);
        }

        var problems = new List<AnimationGraphProblem>();
        bool strict = document.Version >= AnimationGraphUpgrade.Current;
        var texts = new List<AnimationGraphProblem>();
        document = AnimationGraphUpgrade.Upgrade(document, texts);

        var parameters = new List<AnimationParameterDef>(document.Parameters.Count);
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (GraphParameter parameter in document.Parameters)
        {
            float value = 0f;
            if (parameter.Value.Length > 0 && !TryValue(parameter.Value, out value) && strict)
            {
                problems.Add(new AnimationGraphProblem("", $"The parameter '{parameter.Name}' starts as '{parameter.Value}', which is not a number, true or false."));
            }

            if (!indices.TryAdd(parameter.Name, parameters.Count))
            {
                problems.Add(new AnimationGraphProblem("", $"The parameter '{parameter.Name}' is there twice."));
                continue;
            }

            parameters.Add(new AnimationParameterDef(parameter.Name, parameter.Type, AnimationParameterDef.Fit(parameter.Type, parameter.Type == GraphParameterType.Trigger ? 0f : value)));
        }

        var work = new Work(indices, parameters, strict);
        work.Problems.AddRange(problems);
        int source = Body(work, document, "", out bool complete);
        work.Problems.AddRange(texts.Where(problem => work.Nodes.Exists(node => node.Id == problem.Node))); // of the nodes that show, as version 1 did
        if (!complete || work.Problems.Count > 0)
        {
            return new AnimationGraphCompileResult(null, work.Problems);
        }

        int output = work.Add(new CompiledAnimNode("", AnimationGraphRegistry.Output, [source]), 0);
        return new AnimationGraphCompileResult(new CompiledAnimationGraph(work.Nodes, output, parameters), []);
    }

    /// <summary>Reads what a parameter or a condition is written as: a number, <c>true</c> (1) or <c>false</c> (0).</summary>
    public static bool TryValue(string text, out float value)
    {
        ArgumentNullException.ThrowIfNull(text);
        string trimmed = text.Trim();
        if (trimmed is "true" or "false")
        {
            value = trimmed == "true" ? 1f : 0f;
            return true;
        }

        return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
    }

    // A graph that ends in a Pose Output: gives the node that is linked to it, or -1.
    private static int Body(Work work, GraphDocument body, string path, out bool complete)
    {
        complete = false;
        string where = path.Length == 0 ? "Animation graph" : "The graph inside";
        if (body.HasCycle())
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"{where} contains a cycle."));
            return -1;
        }

        GraphNode[] outputs = [.. body.Nodes.Where(static node => node.Type == AnimationGraphRegistry.Output)];
        if (outputs.Length != 1)
        {
            work.Problems.Add(outputs.Length == 0
                ? new AnimationGraphProblem(path, $"{where} is missing an '{AnimationGraphRegistry.Output}' node.")
                : new AnimationGraphProblem(Join(path, outputs[1].Id), $"{where} must have exactly one '{AnimationGraphRegistry.Output}' node."));
            return -1;
        }

        var incoming = new Dictionary<(string Node, string Pin), string>();
        foreach (GraphLink link in body.Links)
        {
            incoming[(link.ToNode, link.ToPin)] = link.FromNode;
        }

        var done = new Dictionary<string, int>(StringComparer.Ordinal);
        int Visit(string id, int chain)
        {
            if (done.TryGetValue(id, out int known))
            {
                return known;
            }

            GraphNode? node = body.FindNode(id);
            if (node is null || chain > MaxChain)
            {
                if (node is not null)
                {
                    work.Problems.Add(new AnimationGraphProblem(Join(path, id), $"There are more than {MaxChain} nodes in a row."));
                }

                return done[id] = -1;
            }

            var inputs = new List<int>();
            foreach (GraphPin pin in node.Pins)
            {
                if (pin.Direction == GraphPinDirection.In)
                {
                    inputs.Add(incoming.TryGetValue((id, pin.Name), out string? from) ? Visit(from, chain + 1) : -1);
                }
            }

            return done[id] = Node(work, node, Join(path, id), [.. inputs]);
        }

        int source = -1;
        foreach (GraphPin pin in outputs[0].Pins)
        {
            if (pin.Direction == GraphPinDirection.In && incoming.TryGetValue((outputs[0].Id, pin.Name), out string? from))
            {
                source = Visit(from, 1);
                break;
            }
        }

        complete = true;
        return source;
    }

    private static int Node(Work work, GraphNode node, string path, int[] inputs)
    {
        int depth = 1 + inputs.Select(work.DepthOf).DefaultIfEmpty(0).Max();
        var compiled = new CompiledAnimNode(path, node.Type, inputs);
        switch (node.Type)
        {
            case AnimationGraphRegistry.Clip:
                compiled = compiled with { Play = Play(work, node, path) };
                break;

            case AnimationGraphRegistry.Blend or AnimationGraphRegistry.Layer:
                compiled = compiled with
                {
                    Parameter = Parameter(work, node, path),
                    Weight = Number(work, node, path, "weight", node.Type == AnimationGraphRegistry.Blend ? 0.5f : 1f),
                    MaskJoint = Text(node, "maskJoint"),
                    Sync = Flag(node, "sync"),
                };
                break;

            case AnimationGraphRegistry.Blend1D:
                compiled = compiled with { Parameter = Parameter(work, node, path), Thresholds = Thresholds(work, Text(node, "thresholds"), path), Sync = Flag(node, "sync") };
                break;

            case AnimationGraphRegistry.Machine:
                compiled = Machine(work, node, path, compiled, ref depth);
                break;

            default:
                work.Problems.Add(new AnimationGraphProblem(path, AnimationGraphRegistry.Find(node.Type) is null
                    ? $"The node has unknown type '{node.Type}'."
                    : $"A node of the type '{node.Type}' has no place here."));
                break;
        }

        if (depth > MaxChain)
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"There are more than {MaxChain} nodes in a row, with those inside nodes."));
        }

        return work.Add(compiled, depth);
    }

    // The clip of a Sample Clip node or of a state and how it plays.
    private static AnimationStateDef Play(Work work, GraphNode node, string path) =>
        new(Text(node, "name") is { Length: > 0 } name ? name : node.Id, Text(node, "clip"), !bool.TryParse(Text(node, "loop"), out bool loop) || loop, Number(work, node, path, "speed", 1f))
        {
            Id = node.Id,
            Offset = Number(work, node, path, "offset", 0f),
            Mirror = Flag(node, "mirror"),
            Events = [.. node.Events],
        };

    private static CompiledAnimNode Machine(Work work, GraphNode node, string path, CompiledAnimNode compiled, ref int depth)
    {
        if (node.Inner is not { } inner)
        {
            return compiled;
        }

        var states = new List<AnimationStateDef>();
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (GraphNode state in inner.Nodes)
        {
            string statePath = Join(path, state.Id);
            if (state.Type == AnimationGraphRegistry.AnyState)
            {
                indices[state.Id] = AnimationTransitionDef.AnyState;
                continue;
            }

            if (state.Type != AnimationGraphRegistry.State)
            {
                work.Problems.Add(new AnimationGraphProblem(statePath, $"A state machine holds states, and '{state.Type}' is none."));
                continue;
            }

            AnimationStateDef play = Play(work, state, statePath);
            if (state.Inner is { } graph)
            {
                play = play with { ClipName = "", Graph = Body(work, graph, statePath, out _) };
                depth = Math.Max(depth, 1 + work.DepthOf(play.Graph));
                if (play.Events.Any(static e => e.Moment == GraphEventMoment.Time))
                {
                    work.Problems.Add(new AnimationGraphProblem(statePath, "An event at a time needs a clip: put it on the clip in the graph of the state."));
                }
            }
            else if (play.ClipName.Length == 0)
            {
                work.Problems.Add(new AnimationGraphProblem(statePath, $"The state '{play.Name}' has neither a clip nor a graph."));
            }

            indices[state.Id] = states.Count;
            states.Add(play);
        }

        var transitions = new List<AnimationTransitionDef>();
        for (int i = 0; i < inner.Transitions.Count; i++)
        {
            GraphTransition transition = inner.Transitions[i];
            void Problem(string message) => work.Problems.Add(new AnimationGraphProblem(path, $"The transition {transition.From} -> {transition.To} {message}") { Transition = i });
            if (!indices.TryGetValue(transition.From, out int from) || !indices.TryGetValue(transition.To, out int to) || to < 0)
            {
                Problem("is not to a state.");
                continue;
            }

            if (transition.Conditions.Count == 0 && transition.Exit is null)
            {
                Problem("has no condition and does not wait for the state to have played: it would begin at once.");
            }

            var conditions = new List<AnimationConditionDef>(transition.Conditions.Count);
            foreach (GraphCondition condition in transition.Conditions)
            {
                if (!work.ParameterIndices.TryGetValue(condition.Parameter, out int parameter))
                {
                    Problem($"looks at '{condition.Parameter}', which is no parameter of the graph.");
                }
                else if (!TryValue(condition.Value, out float value))
                {
                    Problem($"compares '{condition.Parameter}' to '{condition.Value}', which is not a number, true or false.");
                }
                else if (work.Parameters[parameter].Type == GraphParameterType.Trigger && (condition.Compare != TransitionCompare.Equal || value != 1f))
                {
                    Problem($"compares the trigger '{condition.Parameter}': a trigger is set or not.");
                }
                else
                {
                    conditions.Add(new AnimationConditionDef(parameter, condition.Compare, value));
                }
            }

            transitions.Add(new AnimationTransitionDef(from, to)
            {
                Conditions = conditions,
                Duration = transition.Duration,
                Curve = transition.Curve,
                Exit = transition.Exit,
                Interrupt = transition.Interrupt,
                Sync = transition.Sync,
            });
        }

        string first = Text(node, "default");
        int start = 0;
        if (first.Length > 0 && (!indices.TryGetValue(first, out start) || start < 0))
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"The state machine starts in '{first}', which is no state of it."));
        }

        return compiled with { States = states, Transitions = transitions, DefaultState = Math.Max(0, start) };
    }

    private static string Join(string path, string id) => path.Length == 0 ? id : $"{path}/{id}";

    private static string Text(GraphNode node, string name) => node.FindProperty(name)?.Value ?? "";

    private static bool Flag(GraphNode node, string name) => bool.TryParse(Text(node, name), out bool value) && value;

    private static float Number(Work work, GraphNode node, string path, string name, float usual)
    {
        string text = Text(node, name);
        if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value))
        {
            return value;
        }

        if (text.Length > 0 && work.Strict)
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"'{text}' in {name} is not a number."));
        }

        return usual;
    }

    // The parameter that a blend follows, or -1.
    private static int Parameter(Work work, GraphNode node, string path)
    {
        string name = Text(node, "param");
        if (name.Length == 0)
        {
            return -1;
        }

        if (!work.ParameterIndices.TryGetValue(name, out int index))
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"'{name}' is no parameter of the graph."));
            return -1;
        }

        if (work.Parameters[index].Type == GraphParameterType.Trigger)
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"A blend cannot follow '{name}', which is a trigger."));
        }

        return index;
    }

    private static float[] Thresholds(Work work, string text, string path)
    {
        string[] parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var result = new float[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]))
            {
                work.Problems.Add(new AnimationGraphProblem(path, $"invalid threshold '{parts[i]}'."));
            }
        }

        return result;
    }
}
