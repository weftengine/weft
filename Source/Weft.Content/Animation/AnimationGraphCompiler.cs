using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Assets;

namespace Weft.Content.Animation;

/// <summary>Finds the animation graph that a <c>graph.use</c> node names.</summary>
/// <param name="reference">What the node names: a path, a <c>uid://</c> or both.</param>
/// <param name="path">The path of the file, also when it cannot be read.</param>
/// <returns>The graph, as it is in the file.</returns>
/// <exception cref="ContentException">There is no such file, or it is no animation graph.</exception>
public delegate GraphDocument OpenAnimationGraph(string reference, out string path);

/// <summary>Compiles an animation graph (<see cref="GraphDocument"/>, <c>.wagh</c>) into a <see cref="CompiledAnimationGraph"/>, all its levels into one list of nodes, and says what is wrong with it and where.</summary>
public static class AnimationGraphCompiler
{
    /// <summary>How long a chain of nodes that feed each other may be, through the graphs inside nodes too.</summary>
    public const int MaxChain = 256;

    private sealed class Work(OpenAnimationGraph? open)
    {
        public readonly List<CompiledAnimNode> Nodes = [];
        public readonly List<int> Depths = [];
        public readonly List<AnimationGraphProblem> Problems = [];
        public readonly Dictionary<string, int> ParameterIndices = new(StringComparer.Ordinal);
        public readonly List<AnimationParameterDef> Parameters = [];
        public readonly OpenAnimationGraph? Open = open;

        /// <summary>The graphs that were asked for: the path and the document of each, or what is wrong with it.</summary>
        public readonly Dictionary<string, (string Path, GraphDocument? Document, string Problem)> Opened = new(StringComparer.Ordinal);

        /// <summary>The goals that nodes let go of.</summary>
        public readonly HashSet<string> Goals = new(StringComparer.Ordinal);

        /// <summary>The files that the one being compiled is used by.</summary>
        public readonly List<string> Users = [];

        /// <summary>Whether there are too many nodes: nothing more is added.</summary>
        public bool IsFull;

        public int Add(CompiledAnimNode node, int depth)
        {
            Nodes.Add(node);
            Depths.Add(depth);
            return Nodes.Count - 1;
        }

        public int DepthOf(int node) => node < 0 ? 0 : Depths[node];
    }

    /// <summary>What finds the graphs that others use in <paramref name="files"/>.</summary>
    /// <param name="files">The files.</param>
    /// <param name="assets">Where a <c>uid://</c> is looked up; without it only paths are found.</param>
    public static OpenAnimationGraph From(VirtualFileSystem files, AssetDatabase? assets)
    {
        ArgumentNullException.ThrowIfNull(files);
        return (string reference, out string path) =>
        {
            path = reference;
            if (AssetRef.TryParse(reference, out AssetRef parsed))
            {
                path = assets?.Resolve(parsed) ?? (parsed.HasPath ? parsed.Path : reference);
            }

            if (!VfsPath.TryParse(path, out string canonical, out string? wrong))
            {
                throw new ContentException($"'{path}' is no path of an animation graph: {wrong}");
            }

            path = canonical;
            if (!files.FileExists(path))
            {
                throw new ContentException($"There is no file at {path}.");
            }

            return GraphDocument.Load(files, path);
        };
    }

    /// <summary>Validates and compiles <paramref name="document"/>.</summary>
    /// <param name="document">The graph.</param>
    /// <param name="open">What finds the graphs that it uses (<see cref="From"/>); without it a graph that uses one does not compile.</param>
    /// <param name="path">The path of the graph, so that one that uses itself is found out.</param>
    public static AnimationGraphCompileResult Compile(GraphDocument document, OpenAnimationGraph? open = null, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Format != AssetFormats.AnimationGraph)
        {
            return new AnimationGraphCompileResult(null, [new AnimationGraphProblem("", $"Expected an animation graph ({AssetFormats.AnimationGraph.Extension}), got {document.Format.Label.ToLowerInvariant()} ({document.Format.Extension}).")]);
        }

        var work = new Work(open);
        if (path is not null)
        {
            work.Users.Add(path);
        }

        int source = Document(work, document, "", out bool complete);
        string[] uses = [.. work.Opened.Values.Select(static used => used.Path).Distinct(StringComparer.Ordinal)];
        if (!complete || work.Problems.Count > 0)
        {
            return new AnimationGraphCompileResult(null, work.Problems) { Uses = uses };
        }

        int output = work.Add(new CompiledAnimNode("", AnimationGraphRegistry.Output, [source]), 0);
        return new AnimationGraphCompileResult(new CompiledAnimationGraph(work.Nodes, output, work.Parameters), []) { Uses = uses };
    }

    // A whole file, the graph itself or one that it uses: its parameters join those there are.
    private static int Document(Work work, GraphDocument document, string path, out bool complete)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (GraphParameter parameter in document.Parameters)
        {
            float value = 0f;
            if (parameter.Value.Length > 0 && !TryValue(parameter.Value, out value))
            {
                work.Problems.Add(new AnimationGraphProblem(path, $"The parameter '{parameter.Name}' starts as '{parameter.Value}', which is not a number, true or false."));
            }

            if (!names.Add(parameter.Name))
            {
                work.Problems.Add(new AnimationGraphProblem(path, $"The parameter '{parameter.Name}' is there twice."));
                continue;
            }

            if (work.ParameterIndices.TryGetValue(parameter.Name, out int known))
            {
                if (work.Parameters[known].Type != parameter.Type)
                {
                    work.Problems.Add(new AnimationGraphProblem(path, $"The parameter '{parameter.Name}' is {Named(parameter.Type)} here and {Named(work.Parameters[known].Type)} in the graph that uses this one."));
                }

                continue;
            }

            work.ParameterIndices[parameter.Name] = work.Parameters.Count;
            work.Parameters.Add(new AnimationParameterDef(parameter.Name, parameter.Type, AnimationParameterDef.Fit(parameter.Type, parameter.Type == GraphParameterType.Trigger ? 0f : value)));
        }

        return Body(work, document, path, out complete);
    }

    private static string Named(GraphParameterType type) => type switch
    {
        GraphParameterType.Integer => "a whole number",
        GraphParameterType.Boolean => "yes or no",
        GraphParameterType.Trigger => "a trigger",
        _ => "a number",
    };

    // The graph that a node uses, in its place: the node that feeds its output. What is wrong in it is said of the node, with the file.
    private static int Used(Work work, GraphNode node, string path)
    {
        string reference = Text(node, "graph");
        if (reference.Length == 0)
        {
            work.Problems.Add(new AnimationGraphProblem(path, "The node names no graph."));
            return -1;
        }

        if (!work.Opened.TryGetValue(reference, out (string Path, GraphDocument? Document, string Problem) used))
        {
            used = (reference, null, "Other graphs cannot be read here.");
            try
            {
                used.Document = work.Open?.Invoke(reference, out used.Path);
            }
            catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
            {
                used.Problem = e.Message;
            }

            work.Opened[reference] = used;
        }

        if (used.Document is not { } document || document.Format != AssetFormats.AnimationGraph)
        {
            work.Problems.Add(new AnimationGraphProblem(path, used.Document is null ? used.Problem : $"{used.Path} is no animation graph."));
            return -1;
        }

        if (work.Users.Contains(used.Path) || work.Users.Count > GraphDocument.MaxDepth)
        {
            work.Problems.Add(new AnimationGraphProblem(path, work.Users.Contains(used.Path)
                ? $"{used.Path} uses itself{(work.Users[^1] == used.Path ? "" : $", through {string.Join(" and ", work.Users.Skip(work.Users.IndexOf(used.Path) + 1))}")}."
                : $"More than {GraphDocument.MaxDepth} graphs use each other in a row."));
            return -1;
        }

        int first = work.Problems.Count;
        work.Users.Add(used.Path);
        int source = Document(work, document, path, out _);
        work.Users.RemoveAt(work.Users.Count - 1);
        for (int i = first; i < work.Problems.Count; i++)
        {
            AnimationGraphProblem problem = work.Problems[i];
            string inside = problem.Node.Length > path.Length ? $"Node '{problem.Node[(path.Length + 1)..]}': " : "";
            bool isNamed = problem.Message.StartsWith("In ", StringComparison.Ordinal); // of a graph that this one uses
            work.Problems[i] = new AnimationGraphProblem(path, isNamed ? problem.Message : $"In {used.Path}: {inside}{problem.Message}");
        }

        return source;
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

            if (work.IsFull)
            {
                return done[id] = -1;
            }

            if (work.Nodes.Count >= GraphDocument.MaxNodes)
            {
                work.IsFull = true;
                work.Problems.Add(new AnimationGraphProblem(Join(path, id), $"There are more than {GraphDocument.MaxNodes} nodes, with those of the graphs that are used."));
                return done[id] = -1;
            }

            if (node.Type == AnimationGraphRegistry.Use)
            {
                return done[id] = Used(work, node, Join(path, id));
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
                    Mask = Text(node, "mask").Trim(),
                    Adds = Is(work, node, path, "mode", AnimationGraphRegistry.LayerReplaces, AnimationGraphRegistry.LayerAdds),
                    FromRest = Is(work, node, path, "from", AnimationGraphRegistry.LayerFromStart, AnimationGraphRegistry.LayerFromRest),
                    InCharacter = Is(work, node, path, "space", AnimationGraphRegistry.LayerInJoints, AnimationGraphRegistry.LayerInCharacter),
                    Sync = Flag(node, "sync"),
                };
                break;

            case AnimationGraphRegistry.Slot:
                compiled = compiled with
                {
                    Slot = Text(node, "slot").Trim(),
                    Mask = Text(node, "mask").Trim(),
                    Adds = Is(work, node, path, "mode", AnimationGraphRegistry.LayerReplaces, AnimationGraphRegistry.LayerAdds),
                    FromRest = Is(work, node, path, "from", AnimationGraphRegistry.LayerFromStart, AnimationGraphRegistry.LayerFromRest),
                    InCharacter = Is(work, node, path, "space", AnimationGraphRegistry.LayerInJoints, AnimationGraphRegistry.LayerInCharacter),
                };
                break;

            case AnimationGraphRegistry.Release:
                compiled = compiled with { Goal = Text(node, "goal").Trim(), Parameter = Parameter(work, node, path), Weight = Number(work, node, path, "weight", 1f) };
                if (compiled.Goal.Length == 0)
                {
                    work.Problems.Add(new AnimationGraphProblem(path, $"The node names no goal: it is '{AnimationGraphRegistry.GoalFeet}', '{AnimationGraphRegistry.GoalLook}', or the joint that reaches."));
                }
                else if (work.Goals.Add(compiled.Goal) && work.Goals.Count == AnimationGraphRegistry.MaxGoals + 1)
                {
                    work.Problems.Add(new AnimationGraphProblem(path, $"The graph releases more than {AnimationGraphRegistry.MaxGoals} goals."));
                }

                break;

            case AnimationGraphRegistry.Blend1D:
                compiled = compiled with { Parameter = Parameter(work, node, path), Thresholds = Thresholds(work, Text(node, "thresholds"), path), Sync = Flag(node, "sync") };
                if (inputs.Skip(compiled.Thresholds.Count).Any(static input => input >= 0))
                {
                    work.Problems.Add(new AnimationGraphProblem(path, $"The blend has {compiled.Thresholds.Count} thresholds, and an input after those is linked: it would never play."));
                }

                break;

            case AnimationGraphRegistry.Blend2D:
                compiled = compiled with { Parameter = Parameter(work, node, path), ParameterY = Parameter(work, node, path, "paramY"), Plane = Plane(work, Text(node, "points"), path, inputs), Sync = Flag(node, "sync") };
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

    // Whether a property that is one of two words is the second. The first is what it is when the node does not say.
    private static bool Is(Work work, GraphNode node, string path, string property, string usual, string other)
    {
        string value = Text(node, property);
        if (value.Length > 0 && value != usual && value != other)
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"The property '{property}' is '{value}': it is '{usual}' or '{other}'."));
        }

        return value == other;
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
            void Problem(string message) => work.Problems.Add(new AnimationGraphProblem(path, $"The transition {NameIn(inner, transition.From)} -> {NameIn(inner, transition.To)} {message}") { Transition = i });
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

    // What a person reads for a state: its name, or its id.
    private static string NameIn(GraphDocument states, string id) => states.FindNode(id) switch
    {
        { Type: AnimationGraphRegistry.AnyState } => "any state",
        { } node when Text(node, "name") is { Length: > 0 } name => name,
        _ => id,
    };

    private static string Join(string path, string id) => path.Length == 0 ? id : $"{path}/{id}";

    private static string Text(GraphNode node, string name) => node.FindProperty(name)?.Value ?? "";

    private static bool Flag(GraphNode node, string name) => bool.TryParse(Text(node, name), out bool value) && value;

    private static float Number(Work work, GraphNode node, string path, string name, float usual)
    {
        string text = Text(node, name);
        if (TryNumber(text, out float value))
        {
            return value;
        }

        if (text.Length > 0)
        {
            work.Problems.Add(new AnimationGraphProblem(path, $"'{text}' in {name} is not a number."));
        }

        return usual;
    }

    // The parameter that a blend follows, or -1.
    private static int Parameter(Work work, GraphNode node, string path, string property = "param")
    {
        string name = Text(node, property);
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
            if (!TryNumber(parts[i], out result[i]))
            {
                work.Problems.Add(new AnimationGraphProblem(path, $"invalid threshold '{parts[i]}'."));
            }
        }

        return result;
    }

    // The points of the inputs that are linked: "0 0, 0 1.5" has one for each input, across and up.
    private static BlendPlane Plane(Work work, string text, string path, int[] inputs)
    {
        string[] parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var points = new List<Vector2>();
        for (int i = 0; i < inputs.Length; i++)
        {
            if (inputs[i] < 0)
            {
                continue;
            }

            if (i >= parts.Length)
            {
                work.Problems.Add(new AnimationGraphProblem(path, $"The blend has {parts.Length} points, and an input after those is linked: it would never play."));
                break;
            }

            string[] numbers = parts[i].Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (numbers.Length != 2 || !TryNumber(numbers[0], out float x) || !TryNumber(numbers[1], out float y))
            {
                work.Problems.Add(new AnimationGraphProblem(path, $"The point '{parts[i]}' is not two numbers."));
                continue;
            }

            points.Add(new Vector2(x, y));
        }

        var plane = new BlendPlane(points);
        if (plane.Twins is { } twins)
        {
            work.Problems.Add(new AnimationGraphProblem(path, string.Create(CultureInfo.InvariantCulture, $"Two inputs are at the same point ({points[twins.First].X} {points[twins.First].Y}): the second would never play.")));
        }

        return plane;
    }

    private static bool TryNumber(string text, out float value) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
