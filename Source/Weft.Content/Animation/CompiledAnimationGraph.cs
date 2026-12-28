using System;
using System.Collections.Generic;
using System.Linq;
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

/// <summary>A parameter of a <see cref="CompiledAnimationGraph"/>.</summary>
/// <param name="Name">The name scripts use.</param>
/// <param name="Type">What it holds.</param>
/// <param name="Start">What it is until a script sets it: 0 and 1 for no and yes.</param>
public sealed record AnimationParameterDef(string Name, GraphParameterType Type, float Start)
{
    /// <summary><paramref name="value"/> as a parameter of <paramref name="type"/> holds it: the nearest whole number, 0 or 1 for yes or no.</summary>
    public static float Fit(GraphParameterType type, float value) => type switch
    {
        GraphParameterType.Integer => MathF.Round(value),
        GraphParameterType.Boolean or GraphParameterType.Trigger => value != 0f ? 1f : 0f,
        _ => value,
    };
}

/// <summary>What a state of a <c>state.machine</c> node plays, or a <c>clip.sample</c> node.</summary>
/// <param name="Name">The state's name.</param>
/// <param name="ClipName">The clip it plays: the name of one of the model's, or one of another file, <c>res://anims/walk.glb#Walk</c>. Empty for a state that plays a graph instead (<see cref="Graph"/>).</param>
/// <param name="Loop">Whether the clip starts again at its end.</param>
/// <param name="Speed">The speed of the clip or the graph; a negative one plays a clip backwards, from its end.</param>
public sealed record AnimationStateDef(string Name, string ClipName, bool Loop, float Speed)
{
    /// <summary>The id of the node.</summary>
    public string Id { get; init; } = "";

    /// <summary>Where it begins, as a share of its length.</summary>
    public float Offset { get; init; }

    /// <summary>Whether it is played with the left and the right changed.</summary>
    public bool Mirror { get; init; }

    /// <summary>The index of the node whose pose the state shows when it has a graph of its own, or -1.</summary>
    public int Graph { get; init; } = -1;

    /// <summary>What scripts are told while it plays.</summary>
    public IReadOnlyList<GraphEvent> Events { get; init; } = [];
}

/// <summary>One condition of an <see cref="AnimationTransitionDef"/>.</summary>
/// <param name="Parameter">The index of the parameter in <see cref="CompiledAnimationGraph.Parameters"/>.</param>
/// <param name="Compare">How it compares to <paramref name="Value"/>.</param>
/// <param name="Value">The value; 0 and 1 for no and yes.</param>
public readonly record struct AnimationConditionDef(int Parameter, TransitionCompare Compare, float Value);

/// <summary>One transition of a <c>state.machine</c> node (<see cref="GraphTransition"/>).</summary>
/// <param name="From">The index of the state it leaves, or <see cref="AnyState"/>.</param>
/// <param name="To">The index of the state it goes to.</param>
public sealed record AnimationTransitionDef(int From, int To)
{
    /// <summary>A transition from whatever state is played.</summary>
    public const int AnyState = -1;

    /// <summary>What has to hold: all of them.</summary>
    public IReadOnlyList<AnimationConditionDef> Conditions { get; init; } = [];

    /// <summary>How long one pose takes to become the other, in seconds.</summary>
    public float Duration { get; init; }

    /// <summary>How it goes from one pose to the other.</summary>
    public TransitionCurve Curve { get; init; }

    /// <summary>How much of the state has to have played (<see cref="GraphTransition.Exit"/>), or null.</summary>
    public float? Exit { get; init; }

    /// <summary>Which transitions may begin while it goes on.</summary>
    public TransitionInterrupt Interrupt { get; init; } = TransitionInterrupt.Target;

    /// <summary>Whether the state it goes to begins where the one it leaves is (<see cref="GraphTransition.Sync"/>).</summary>
    public bool Sync { get; init; }
}

/// <summary>A node of a <see cref="CompiledAnimationGraph"/>.</summary>
/// <param name="Id">The path of the node: its id, after those of the nodes whose graphs it is in (<c>machine/run/blend</c>). Empty for the output.</param>
/// <param name="Type">The node type (<see cref="AnimationGraphRegistry"/>).</param>
/// <param name="InputNodeIndices">The nodes linked to its input pins, in the order of the pins; -1 for one with no link.</param>
public sealed record CompiledAnimNode(string Id, string Type, int[] InputNodeIndices)
{
    /// <summary>What a <c>clip.sample</c> node plays.</summary>
    public AnimationStateDef? Play { get; init; }

    /// <summary>The index of the parameter that a blend follows, or -1.</summary>
    public int Parameter { get; init; } = -1;

    /// <summary>The index of the second parameter that a <c>blend.2d</c> node follows, or -1.</summary>
    public int ParameterY { get; init; } = -1;

    /// <summary>The weight of a blend that follows no parameter.</summary>
    public float Weight { get; init; }

    /// <summary>Whether a blend plays its inputs in step: all at the same share of their lengths, which take as long as the blend of them does.</summary>
    public bool Sync { get; init; }

    /// <summary>The slot whose actions an <c>action.slot</c> node shows. Empty for the one that actions play in which name none.</summary>
    public string Slot { get; init; } = "";

    /// <summary>The goal that a <c>goal.release</c> node lets go of: <see cref="AnimationGraphRegistry.GoalFeet"/>, <see cref="AnimationGraphRegistry.GoalLook"/>, or the joint or the socket that reaches for it.</summary>
    public string Goal { get; init; } = "";

    /// <summary>The part of the body that a <c>blend.layer</c> node, or an <c>action.slot</c> node, is for: a mask of the model's skeleton (<see cref="SkeletonAsset.Masks"/>), or a joint with those below it. Empty for the whole body.</summary>
    public string Mask { get; init; } = "";

    /// <summary>Whether a <c>blend.layer</c> node, or what an <c>action.slot</c> node shows, is added to the pose under it, as what it does away from another pose, and not shown in its place.</summary>
    public bool Adds { get; init; }

    /// <summary>Whether that other pose is the rest pose, and not the start of the clips of the layer.</summary>
    public bool FromRest { get; init; }

    /// <summary>Whether the joints of a <c>blend.layer</c> or <c>action.slot</c> node are turned as they are in the character, and not relative to what they hang from.</summary>
    public bool InCharacter { get; init; }

    /// <summary>Where the parameter has each input of a <c>blend.1d</c> node.</summary>
    public IReadOnlyList<float> Thresholds { get; init; } = [];

    /// <summary>Where the two parameters have the inputs of a <c>blend.2d</c> node: a point for each one that is linked, in the order of the pins.</summary>
    public BlendPlane? Plane { get; init; }

    /// <summary>The states of a <c>state.machine</c> node.</summary>
    public IReadOnlyList<AnimationStateDef> States { get; init; } = [];

    /// <summary>The transitions of a <c>state.machine</c> node, in the order they are tried in.</summary>
    public IReadOnlyList<AnimationTransitionDef> Transitions { get; init; } = [];

    /// <summary>The index of the state a <c>state.machine</c> node begins in.</summary>
    public int DefaultState { get; init; }
}

/// <summary>An animation graph that is ready to be played: the nodes of all its levels in one list. It is shared by the entities that play it (<c>AnimationGraphInstance</c> is what each has).</summary>
public sealed class CompiledAnimationGraph
{
    private readonly Dictionary<string, int> _parameters;

    /// <summary>Makes a graph of nodes that are compiled.</summary>
    public CompiledAnimationGraph(IReadOnlyList<CompiledAnimNode> nodes, int outputNodeIndex, IReadOnlyList<AnimationParameterDef> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        Nodes = nodes;
        OutputNodeIndex = outputNodeIndex;
        Parameters = parameters;
        _parameters = parameters.Select(static (parameter, index) => (parameter.Name, index)).ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>The nodes that show in the output, those that feed another before it.</summary>
    public IReadOnlyList<CompiledAnimNode> Nodes { get; }

    /// <summary>Index of the <c>output.pose</c> node in <see cref="Nodes"/>.</summary>
    public int OutputNodeIndex { get; }

    /// <summary>The parameters, in file order.</summary>
    public IReadOnlyList<AnimationParameterDef> Parameters { get; }

    /// <summary>The index in <see cref="Parameters"/> of the one called <paramref name="name"/>, or -1.</summary>
    public int FindParameter(string name) => _parameters.GetValueOrDefault(name, -1);
}

/// <summary>Something that is wrong with an animation graph.</summary>
/// <param name="Node">The path of the node it is in (<c>machine/run/blend</c>), or empty for the graph itself.</param>
/// <param name="Message">What is wrong.</param>
public sealed record AnimationGraphProblem(string Node, string Message)
{
    /// <summary>The index of the transition it is in, among those of the graph inside <see cref="Node"/>, or -1.</summary>
    public int Transition { get; init; } = -1;

    /// <inheritdoc/>
    public override string ToString() => Node.Length == 0 ? Message : $"Node '{Node}': {Message}";
}

/// <summary>Result of compiling an animation <see cref="GraphDocument"/>.</summary>
public sealed class AnimationGraphCompileResult(CompiledAnimationGraph? graph, IReadOnlyList<AnimationGraphProblem> problems)
{
    /// <summary>The paths of the graphs that this one uses, through others too, whether they were found or not: when one of them changes, this one has to be compiled again.</summary>
    public IReadOnlyCollection<string> Uses { get; init; } = [];

    /// <summary>Compiled graph, or <c>null</c> if compilation failed.</summary>
    public CompiledAnimationGraph? Graph { get; } = graph;

    /// <summary>What is wrong, with the node it is in.</summary>
    public IReadOnlyList<AnimationGraphProblem> Problems { get; } = problems;

    /// <summary>What is wrong, as text.</summary>
    public IReadOnlyList<string> Diagnostics { get; } = [.. problems.Select(static problem => problem.ToString())];

    /// <summary>True when compilation succeeded with no errors.</summary>
    public bool Success => Graph is not null && Problems.Count == 0;
}
