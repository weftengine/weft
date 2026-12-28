using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.Intrinsics;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;

namespace Weft.Rendering.Animation;

/// <summary>
/// What an entity has of the <see cref="CompiledAnimationGraph"/> it plays: the values of the parameters, where each clip is, the states its state machines are in, and root motion.
/// <para>
/// A frame has two passes from the output down. The first moves time on: it decides what the blends mix, begins and ends transitions, and tells of events; a clip that does not show keeps its time too. The second makes the pose of what
/// shows. A clip keeps its place as a share of its length, counted on through the loops: events, exit times and the travel of the root all come from it. Nothing is looked up by name, and nothing is allocated once the graph has met
/// its model.
/// </para>
/// </summary>
public sealed class AnimationGraphInstance
{
    // How close two places in a clip are the same: an event at 0.3 s is met by three steps of 0.1 s.
    private const double Near = 1e-6;

    private readonly CompiledAnimationGraph _graph;
    private readonly float[] _values;
    private readonly bool[] _usedTriggers;
    private Dictionary<string, float>? _undeclared; // what scripts set and the graph has not: it may once it is edited and read again
    private readonly Node[] _nodes;
    private readonly int _source;
    private readonly int _nearest;
    private readonly string[] _slots;
    private readonly string[] _goals;
    private readonly List<AnimationPose> _spare = [];
    private int _spareUsed;
    private uint _frame;
    private Action<string>? _onEvent;
    private SkinData? _skin;
    private SkeletonAsset? _skeleton;
    private bool _isBound;
    private bool _atStart; // while the pose that a layer is added from is made: every clip is where it starts
    private LayerBlender? _layers;
    private PoseMirror? _mirror;
    private RootPath? _path; // while there is root motion
    private IReadOnlyList<AnimationClipData>? _clips;
    private readonly AnimationLibrary? _library;
    private readonly Dictionary<string, uint> _shared = new(StringComparer.Ordinal); // the clips of other files that the nodes name, by what they name them
    private readonly (uint Id, int Version)[] _sharedVersions = [];

    private enum NodeKind : byte
    {
        Other,
        Clip,
        Lerp,
        Blend1D,
        Blend2D,
        Layer,
        Slot,
        Release,
        StateMachine,
    }

    /// <summary>A clip that is played, by a node or a state, or the graph that a state plays instead.</summary>
    private sealed class Play(AnimationStateDef def)
    {
        public readonly AnimationStateDef Def = def;
        public readonly GraphEvent[] Timed = [.. def.Events.Where(static e => e.Moment == GraphEventMoment.Time)];
        public readonly GraphEvent[] Enter = [.. def.Events.Where(static e => e.Moment == GraphEventMoment.Enter)];
        public readonly GraphEvent[] Leave = [.. def.Events.Where(static e => e.Moment == GraphEventMoment.Leave)];
        public AnimationClipData? Clip;

        /// <summary>Where the clip is, as a share of its length, counted on through the loops, and where it was a frame before.</summary>
        public double Position = StartOf(def, def.Offset);
        public double Previous;

        /// <summary>Whether it has begun and not moved yet: an event where it begins counts.</summary>
        public bool Begins = true;

        /// <summary>How much of it has played since its start, in lengths.</summary>
        public double Progress => Clip is not { Duration: > 0f } ? 1 : Def.Speed < 0f ? 1 - Position : Position;

        /// <summary>How many seconds it takes to play once, or 0 for one that stands still.</summary>
        public float Length => Clip is { Duration: > 0f } clip && Def.Speed != 0f ? clip.Duration / MathF.Abs(Def.Speed) : 0f;

        /// <summary>Moves it to where it is when <paramref name="progress"/> lengths of what it is played in step with have played.</summary>
        public void MoveTo(double progress)
        {
            Previous = Position;
            Position = StartOf(Def, Def.Offset + progress);
            Position = Def.Loop ? Position : Math.Clamp(Position, 0, 1);
        }

        public void Begin(double offset)
        {
            Position = Previous = StartOf(Def, offset);
            Begins = true;
        }

        public void GoOnFrom(Play before) => (Position, Previous, Begins) = (before.Position, before.Previous, before.Begins);

        private static double StartOf(AnimationStateDef def, double offset) => def.Speed < 0f ? 1 - offset : offset;
    }

    private sealed class Node
    {
        public NodeKind Kind;
        public uint Frame;
        public Play? Play;

        /// <summary>The two nodes that a blend mixes, -1 for none, and how much of the second. Then a third, over those two.</summary>
        public int A = -1;
        public int B = -1;
        public float Mix;
        public int C = -1;
        public float MixC;

        /// <summary>The one of them that shows most.</summary>
        public int Loudest => MixC > (1f - MixC) * MathF.Max(Mix, 1f - Mix) ? C : Mix > 0.5f ? B : A;

        public int InputA = -1;
        public int InputB = -1;
        public int Parameter = -1;
        public int ParameterY = -1;
        public float Weight;

        /// <summary>Whether a blend plays its inputs in step, and how much it has played, in lengths.</summary>
        public bool Sync;
        public double Position;
        public string Slot = "";
        public int Goal = -1;
        public string MaskName = "";
        public float[]? Mask;

        /// <summary>How a layer, or an action, is put over the pose under it (<see cref="CompiledAnimNode"/>).</summary>
        public bool Adds;
        public bool FromRest;
        public bool InCharacter;

        /// <summary>The inputs of a blend of many that are linked: by where the parameter has each, or as the points of its plane are.</summary>
        public (float Threshold, int Node)[] Entries = [];
        public BlendPlane? Plane;
        public Machine? Machine;
    }

    private sealed class Machine(CompiledAnimNode node)
    {
        public readonly Play[] States = [.. node.States.Select(static state => new Play(state))];
        public readonly AnimationTransitionDef[] Transitions = [.. node.Transitions];
        public readonly int Start = node.DefaultState;

        /// <summary>The state that plays, -1 before the first frame.</summary>
        public int Active = -1;

        /// <summary>The transition that goes on, or null.</summary>
        public AnimationTransitionDef? Fade;

        /// <summary>The state that is left, or -1 when the pose it is left from is <see cref="Frozen"/>.</summary>
        public int Leaving = -1;
        public float Elapsed;

        /// <summary>The pose at the moment a transition was interrupted.</summary>
        public AnimationPose? Frozen;
    }

    /// <summary>Creates a runtime instance for <paramref name="graph"/>.</summary>
    /// <param name="graph">The graph.</param>
    /// <param name="library">Where the clips of other files that the graph names (<c>res://anims/walk.glb#Walk</c>) are; without it only the clips of the model are found.</param>
    public AnimationGraphInstance(CompiledAnimationGraph graph, AnimationLibrary? library = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        _graph = graph;
        _library = library;
        _values = [.. graph.Parameters.Select(static parameter => parameter.Start)];
        _usedTriggers = new bool[_values.Length];
        _nodes = [.. graph.Nodes.Select(Make)];
        _source = graph.Nodes[graph.OutputNodeIndex].InputNodeIndices[0];
        _slots = [.. graph.Nodes.Where(static node => node.Type == AnimationGraphRegistry.Slot).Select(static node => node.Slot)];
        _goals = [.. graph.Nodes.Where(static node => node.Type == AnimationGraphRegistry.Release).Select(static node => node.Goal).Distinct().Take(AnimationGraphRegistry.MaxGoals)];
        for (int i = 0; i < _nodes.Length; i++)
        {
            _nodes[i].Goal = graph.Nodes[i].Type == AnimationGraphRegistry.Release ? Array.IndexOf(_goals, graph.Nodes[i].Goal) : -1;
        }

        _nearest = NearestMachine(graph, _source, new bool[graph.Nodes.Count]);
        if (library is not null)
        {
            foreach (Play play in Plays())
            {
                string clip = play.Def.ClipName;
                if (VfsPath.IsVirtual(clip) && !_shared.ContainsKey(clip) && library.TryLoad(clip, out uint id))
                {
                    _shared[clip] = id;
                }
            }

            _sharedVersions = [.. _shared.Values.Select(static id => (id, -1))];
        }
    }

    /// <summary>
    /// Creates a runtime instance for <paramref name="graph"/> that goes on from <paramref name="previous"/>, which played the graph as it was before a change: with its parameters, in the states it was in and where their clips were, as
    /// far as the nodes are still there.
    /// </summary>
    public AnimationGraphInstance(CompiledAnimationGraph graph, AnimationLibrary? library, AnimationGraphInstance? previous)
        : this(graph, library)
    {
        if (previous is null)
        {
            return;
        }

        for (int i = 0; i < previous._values.Length; i++)
        {
            SetParam(previous._graph.Parameters[i].Name, previous._values[i]);
        }

        foreach ((string name, float value) in previous._undeclared ?? [])
        {
            SetParam(name, value);
        }

        GoOnFrom(previous);
    }

    private void GoOnFrom(AnimationGraphInstance previous)
    {
        var before = new Dictionary<(string Id, string Type), Node>();
        for (int i = 0; i < previous._nodes.Length; i++)
        {
            _ = before.TryAdd((previous._graph.Nodes[i].Id, previous._graph.Nodes[i].Type), previous._nodes[i]);
        }

        for (int i = 0; i < _nodes.Length; i++)
        {
            Node node = _nodes[i];
            if (!before.TryGetValue((_graph.Nodes[i].Id, _graph.Nodes[i].Type), out Node? was))
            {
                continue;
            }

            node.Position = was.Position;
            node.Play?.GoOnFrom(was.Play!);
            if (node.Machine is not { } machine || was.Machine is not { Active: >= 0 } played)
            {
                continue;
            }

            string active = played.States[played.Active].Def.Id;
            machine.Active = Array.FindIndex(machine.States, state => state.Def.Id == active);
            foreach (Play state in machine.States)
            {
                if (Array.Find(played.States, other => other.Def.Id == state.Def.Id) is { } same)
                {
                    state.GoOnFrom(same);
                }
            }
        }
    }

    private static Node Make(CompiledAnimNode node)
    {
        int Input(int index) => index < node.InputNodeIndices.Length ? node.InputNodeIndices[index] : -1;
        return new Node
        {
            Kind = node.Type switch
            {
                AnimationGraphRegistry.Clip => NodeKind.Clip,
                AnimationGraphRegistry.Blend => NodeKind.Lerp,
                AnimationGraphRegistry.Blend1D => NodeKind.Blend1D,
                AnimationGraphRegistry.Blend2D => NodeKind.Blend2D,
                AnimationGraphRegistry.Layer => NodeKind.Layer,
                AnimationGraphRegistry.Slot => NodeKind.Slot,
                AnimationGraphRegistry.Release => NodeKind.Release,
                AnimationGraphRegistry.Machine => NodeKind.StateMachine,
                _ => NodeKind.Other,
            },
            Play = node.Play is { } play ? new Play(play) : null,
            InputA = Input(0),
            InputB = Input(1),
            Parameter = node.Parameter,
            ParameterY = node.ParameterY,
            Weight = node.Weight,
            Sync = node.Sync && node.Type != AnimationGraphRegistry.Layer,
            Slot = node.Slot,
            MaskName = node.Mask,
            Adds = node.Adds,
            FromRest = node.FromRest,
            InCharacter = node.InCharacter,
            Plane = node.Plane,
            Entries = node.Plane is not null ? [.. node.InputNodeIndices.Where(static input => input >= 0).Select(static input => (0f, input))] : [.. node.InputNodeIndices.Zip(node.Thresholds, static (input, threshold) => (Threshold: threshold, Node: input)).Where(static entry => entry.Node >= 0).OrderBy(static entry => entry.Threshold)],
            Machine = node.Type == AnimationGraphRegistry.Machine ? new Machine(node) : null,
        };
    }

    private IEnumerable<Play> Plays() => _nodes.SelectMany(static node => node.Machine is { } machine ? machine.States : node.Play is { } play ? [play] : []);

    /// <summary>The graph that is played.</summary>
    public CompiledAnimationGraph Graph => _graph;

    /// <summary>
    /// The skeleton (<c>.wskl</c>) that the model shares with others, or null for one without: its masks are the parts of the body that layers name, and it says which joints are the left and the right of each other for what is played mirrored. Without it a layer can
    /// name a joint, and the sides are told from the names.
    /// </summary>
    public SkeletonAsset? Skeleton
    {
        get => _skeleton;
        set
        {
            _isBound &= ReferenceEquals(_skeleton, value);
            _skeleton = value;
        }
    }

    /// <summary>
    /// The actions that show in the pose, or null for none: those of a slot where the graph has a node for it, the others over the whole pose. Who sets them moves them on (<see cref="ActionPlayer.Advance"/>) before each
    /// <see cref="Evaluate"/>.
    /// </summary>
    public ActionPlayer? Actions { get; set; }

    /// <summary>The goals that nodes of the graph let go of, in the order of <see cref="AnimationPose.Releases"/>.</summary>
    internal ReadOnlySpan<string> Goals => _goals;

    /// <summary>Whether the graph has a node for the actions of <paramref name="slot"/>.</summary>
    public bool HasSlot(string slot) => Array.IndexOf(_slots, slot) >= 0;

    /// <summary>
    /// Whether the translation of the root joint is taken out of the pose and given as <see cref="LastRootMotionDelta"/> instead: the root of each clip stays where the clip starts, and what the clips move it by, across the
    /// end of a loop too, is blended as their poses are.
    /// </summary>
    public bool RootMotion { get; set; }

    /// <summary>The joint root motion is taken from (default 0).</summary>
    public int RootJointIndex { get; set; }

    /// <summary>What is taken of the movement of that joint, by default all but its turns (<see cref="LastRootMotionTurn"/>); the rest stays in the pose, and so does what a clip keeps there (<see cref="AnimationClipData.RootMotion"/>).</summary>
    public RootMotionParts RootParts { get; set; } = RootMotionParts.Travel | RootMotionParts.Height;

    /// <summary>How far the most recent <see cref="Evaluate"/> moved the root joint, in the model's space (<see cref="RootMotion"/>).</summary>
    public Vector3 LastRootMotionDelta { get; private set; }

    /// <summary>How far it turned to the left meanwhile, about the model's up axis, in radians (<see cref="RootParts"/>).</summary>
    public float LastRootMotionTurn { get; private set; }

    /// <summary>The masks that layers name and that the model has not, neither as a mask of its skeleton nor as a joint: those layers do not show. Another list when it changes.</summary>
    public IReadOnlyList<string> UnknownMasks { get; private set; } = [];

    /// <summary>Whether a clip of another file that the graph names is still being read: evaluated now, the node that plays it would be at rest.</summary>
    public bool IsReading
    {
        get
        {
            foreach ((uint id, _) in _sharedVersions)
            {
                if (_library!.IsReading(id))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Sets a parameter: a number, the nearest whole number for a whole one, and for yes/no and a trigger anything but 0 for yes. A trigger stays set until a transition uses it, or it is set to 0. A value that is not finite is left out.
    /// One that the graph has not is kept, for a graph that has it when it is read again.
    /// </summary>
    /// <returns>Whether the graph has a parameter of that name.</returns>
    public bool SetParam(string name, float value)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        int index = _graph.FindParameter(name);
        if (float.IsFinite(value))
        {
            if (index < 0)
            {
                (_undeclared ??= new(StringComparer.Ordinal))[name] = value;
            }
            else
            {
                _values[index] = AnimationParameterDef.Fit(_graph.Parameters[index].Type, value);
            }
        }

        return index >= 0;
    }

    /// <summary>The value of a parameter, 0 or 1 for no or yes. For one that the graph has not it is what it was set to, and <c>0</c> when it was not set.</summary>
    public float GetParam(string name) =>
        string.IsNullOrEmpty(name) ? 0f : _graph.FindParameter(name) is >= 0 and var index ? _values[index] : _undeclared?.GetValueOrDefault(name) ?? 0f;

    /// <summary>
    /// The name of the state that a state machine is in, or goes to: the machine nearest the output for an empty <paramref name="machine"/>, else the one whose node has that path (<see cref="CompiledAnimNode.Id"/>). Empty before the
    /// first frame, and when there is no such machine.
    /// </summary>
    public string StateOf(string machine = "") => MachineOf(machine) is { Active: >= 0 and var active } found ? found.States[active].Def.Name : "";

    /// <summary>What a state machine is doing, for tools that show it: <paramref name="machine"/> as for <see cref="StateOf"/>. Null before the first frame, and when there is no such machine.</summary>
    public StateMachineStatus? StatusOf(string machine = "")
    {
        if (MachineOf(machine) is not { Active: >= 0 } found)
        {
            return null;
        }

        Play state = found.States[found.Active];
        AnimationTransitionDef? fade = found.Fade;
        return new StateMachineStatus(state.Def, (float)Progress(state))
        {
            Leaving = fade is not null && found.Leaving >= 0 ? found.States[found.Leaving].Def : null,
            Transition = fade is null ? -1 : Array.IndexOf(found.Transitions, fade),
            Shows = fade is null ? 1f : Shape(fade.Curve, Math.Clamp(found.Elapsed / fade.Duration, 0f, 1f)),
        };
    }

    private Machine? MachineOf(string id)
    {
        int index = _nearest;
        if (!string.IsNullOrEmpty(id))
        {
            for (index = _graph.Nodes.Count - 1; index >= 0 && _graph.Nodes[index].Id != id; index--)
            {
            }
        }

        return index >= 0 ? _nodes[index].Machine : null;
    }

    // The first state machine from the output down, through what a blend begins with before what it adds.
    private static int NearestMachine(CompiledAnimationGraph graph, int index, bool[] seen)
    {
        if (index < 0 || seen[index])
        {
            return -1;
        }

        seen[index] = true;
        if (graph.Nodes[index].Type == AnimationGraphRegistry.Machine)
        {
            return index;
        }

        foreach (int input in graph.Nodes[index].InputNodeIndices)
        {
            if (NearestMachine(graph, input, seen) is >= 0 and var found)
            {
                return found;
            }
        }

        return -1;
    }

    /// <summary>Evaluates the animation graph for <paramref name="deltaSeconds"/> into <paramref name="output"/>.</summary>
    public void Evaluate(
        SkinData skin,
        IReadOnlyList<AnimationClipData> clips,
        float deltaSeconds,
        AnimationPose output,
        Action<string>? onEvent = null)
    {
        ArgumentNullException.ThrowIfNull(skin);
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(output);

        Bind(skin, clips);
        if (!HasRoot(skin))
        {
            _path = null;
        }
        else if (_path?.IsFor(skin, RootJointIndex, RootParts) != true)
        {
            _path = new RootPath(skin, RootJointIndex, RootParts);
        }

        _frame++;
        _onEvent = onEvent;
        Advance(_source, float.IsFinite(deltaSeconds) ? MathF.Max(deltaSeconds, 0f) : 0f, heard: true);
        _onEvent = null;
        for (int i = 0; i < _usedTriggers.Length; i++)
        {
            if (_usedTriggers[i])
            {
                _usedTriggers[i] = false;
                _values[i] = 0f;
            }
        }

        Pose(_source, output);
        Actions?.ShowOthers(_slots, output, RootJointIndex, _path);
        (LastRootMotionDelta, LastRootMotionTurn) = _path is null ? (Vector3.Zero, 0f) : (output.RootTravel, output.RootTurn);
    }

    private bool HasRoot(SkinData skin) => RootMotion && (uint)RootJointIndex < (uint)skin.Joints.Length;

    // ---- What the names stand for ---------------------------------------------------------------------------------------------------

    // What the nodes name is looked up when the graph meets a model, not in every frame.
    private void Bind(SkinData skin, IReadOnlyList<AnimationClipData> clips)
    {
        if (!SharedClipsChanged() && _isBound && ReferenceEquals(_skin, skin) && ReferenceEquals(_clips, clips))
        {
            return;
        }

        _isBound = true;

        bool resized = _skin?.Joints.Length != skin.Joints.Length;
        if (resized)
        {
            _spare.Clear();
        }

        _skin = skin;
        _clips = clips;
        List<string>? unknown = null;
        foreach (Node node in _nodes)
        {
            if (node.Machine is { } machine && resized)
            {
                machine.Frozen = null;
                machine.Fade = machine.Leaving < 0 ? null : machine.Fade;
            }

            if (node.Kind == NodeKind.Layer && (node.Adds || node.InCharacter) && _layers?.IsFor(skin) != true)
            {
                _layers = new LayerBlender(skin);
            }

            node.Mask = node.MaskName.Length > 0 ? MaskOf(skin, node.MaskName, ref unknown) : null;
        }

        UnknownMasks = unknown ?? [];
        _mirror = null;
        foreach (Play play in Plays())
        {
            play.Clip = FindClip(clips, play.Def.ClipName, skin);
            _mirror ??= play.Def.Mirror ? PoseMirror.For(skin, _skeleton) : null;
        }
    }

    // How much of each joint is in a part of the body: in a mask of the skeleton, or below a joint. Nothing is in one that is not there.
    private float[] MaskOf(SkinData skin, string name, ref List<string>? unknown)
    {
        if (JointMasks.Find(skin, _skeleton, name) is { } mask)
        {
            return mask;
        }

        (unknown ??= []).Add(name);
        return new float[skin.Joints.Length];
    }

    // The clips of other files: when one is read, or read again because it changed, the nodes look theirs up again.
    private bool SharedClipsChanged()
    {
        bool changed = false;
        for (int i = 0; i < _sharedVersions.Length; i++)
        {
            (uint id, int known) = _sharedVersions[i];
            int version = _library!.VersionOf(id);
            if (version != known)
            {
                _sharedVersions[i] = (id, version);
                changed = true;
            }
        }

        return changed;
    }

    private AnimationClipData? FindClip(IReadOnlyList<AnimationClipData> clips, string name, SkinData skin)
    {
        if (_shared.TryGetValue(name, out uint id))
        {
            return _library!.ClipFor(id, skin);
        }

        for (int i = 0; i < clips.Count && name.Length > 0; i++)
        {
            if (string.Equals(clips[i].Name, name, StringComparison.Ordinal))
            {
                return clips[i];
            }
        }

        return null;
    }

    // ---- The first pass: time -------------------------------------------------------------------------------------------------------

    // Moves a node and those that feed it on by dt. A node that feeds two is moved once. What is not heard tells of no events: of the poses that a blend mixes the one with more weight does, so that a walk and a run do not
    // both put a foot down.
    private void Advance(int index, float dt, bool heard)
    {
        if (index < 0 || _nodes[index] is not { } node || node.Frame == _frame)
        {
            return;
        }

        node.Frame = _frame;
        switch (node.Kind)
        {
            case NodeKind.Clip:
                Advance(node.Play!, dt, heard);
                break;

            case NodeKind.Lerp or NodeKind.Blend1D or NodeKind.Blend2D:
                float length = Length(index);
                node.Position += length > 0f ? dt / length : 0f;
                AdvanceInputs(node, length > 0f, dt, heard);
                break;

            case NodeKind.Layer:
                Weigh(node);
                Advance(node.A, dt, heard && (node.Mix < 1f || node.Mask is not null || node.Adds));
                Advance(node.B, dt, heard && node.Mix > 0f);
                break;

            case NodeKind.Slot or NodeKind.Release:
                Advance(node.InputA, dt, heard);
                break;

            case NodeKind.StateMachine:
                Advance(node.Machine!, dt, heard);
                break;
        }
    }

    private void AdvanceInputs(Node node, bool inStep, float dt, bool heard)
    {
        Weigh(node);
        AdvanceInput(node, node.Loudest, inStep, dt, heard);
        AdvanceInput(node, node.InputA, inStep, dt, heard: false);
        AdvanceInput(node, node.InputB, inStep, dt, heard: false);
        foreach ((_, int input) in node.Entries)
        {
            AdvanceInput(node, input, inStep, dt, heard: false);
        }
    }

    // An input of a blend that plays its inputs in step goes where the blend is; one that has no length of its own (a state machine) goes on by itself.
    private void AdvanceInput(Node blend, int index, bool inStep, float dt, bool heard)
    {
        if (!inStep || index < 0 || Length(index) <= 0f)
        {
            Advance(index, dt, heard);
            return;
        }

        Node node = _nodes[index];
        if (node.Frame == _frame)
        {
            return;
        }

        node.Frame = _frame;
        if (node.Play is { } play)
        {
            play.MoveTo(blend.Position);
            TellTimed(play, play.Clip!, heard);
            return;
        }

        node.Position = blend.Position;
        AdvanceInputs(node, inStep: true, dt, heard);
    }

    // How many seconds a node takes to play once, for the nodes that can be played in step: a clip, and a blend that plays its inputs in step, whose length is between theirs. 0 for the others.
    private float Length(int index)
    {
        if (index < 0)
        {
            return 0f;
        }

        Node node = _nodes[index];
        if (node.Kind == NodeKind.Clip)
        {
            return node.Play!.Length;
        }

        if (node.Kind is NodeKind.Slot or NodeKind.Release)
        {
            return Length(node.InputA);
        }

        if (!node.Sync)
        {
            return 0f;
        }

        Weigh(node);
        float two = Between(node.Mix < 1f ? Length(node.A) : 0f, node.Mix > 0f ? Length(node.B) : 0f, node.Mix);
        return Between(node.MixC < 1f ? two : 0f, node.MixC > 0f ? Length(node.C) : 0f, node.MixC);

        static float Between(float a, float b, float mix) => a <= 0f ? b : b <= 0f ? a : a + ((b - a) * mix);
    }

    // What a blend mixes with the parameter as it is. Without its first pose it is the second alone; a layer with nothing under it is over the rest pose.
    private void Weigh(Node node)
    {
        if (node.Kind == NodeKind.Blend1D)
        {
            (node.A, node.B, node.Mix) = Place(node.Entries, ValueOf(node.Parameter));
            return;
        }

        if (node.Kind == NodeKind.Blend2D)
        {
            BlendPlace place = node.Plane!.Place(new Vector2(ValueOf(node.Parameter), ValueOf(node.ParameterY)));
            int Input(int point) => point >= 0 ? node.Entries[point].Node : -1;
            (node.A, node.B, node.C, node.Mix, node.MixC) = (Input(place.A), Input(place.B), Input(place.C), place.MixB, place.MixC);
            return;
        }

        (node.A, node.B) = (node.InputA, node.InputB);
        node.Mix = node.A < 0 && node.Kind != NodeKind.Layer ? 1f : node.B < 0 ? 0f : Math.Clamp(node.Parameter >= 0 ? _values[node.Parameter] : node.Weight, 0f, 1f);
    }

    private float ValueOf(int parameter) => parameter >= 0 ? _values[parameter] : 0f;

    // The two inputs of a 1D blend the parameter is between, and how far.
    private static (int A, int B, float Mix) Place((float Threshold, int Node)[] entries, float x)
    {
        if (entries.Length == 0)
        {
            return (-1, -1, 0f);
        }

        if (!(x > entries[0].Threshold))
        {
            return (entries[0].Node, -1, 0f);
        }

        for (int i = 1; i < entries.Length; i++)
        {
            if (x < entries[i].Threshold)
            {
                return (entries[i - 1].Node, entries[i].Node, (x - entries[i - 1].Threshold) / (entries[i].Threshold - entries[i - 1].Threshold));
            }
        }

        return (entries[^1].Node, -1, 0f);
    }

    private void Advance(Play play, float dt, bool heard)
    {
        if (play.Def.Graph >= 0)
        {
            Advance(play.Def.Graph, dt * play.Def.Speed, heard);
            return;
        }

        play.Previous = play.Position;
        if (play.Clip is not { Duration: > 0f } clip)
        {
            return;
        }

        play.Position += (double)dt * play.Def.Speed / clip.Duration;
        if (!play.Def.Loop)
        {
            play.Position = Math.Clamp(play.Position, 0, 1);
        }

        TellTimed(play, clip, heard);
    }

    private void TellTimed(Play play, AnimationClipData clip, bool heard)
    {
        if (heard && _onEvent is not null)
        {
            foreach (GraphEvent item in play.Timed)
            {
                if (item.Time <= clip.Duration && Meets((double)item.Time / clip.Duration, play))
                {
                    _onEvent(item.Name);
                }
            }
        }

        play.Begins = false;
    }

    // Whether a clip has come past a place, in either direction and across the end of a loop. Where a clip begins nothing has played yet, so an event there counts too.
    private static bool Meets(double place, Play play)
    {
        if (play.Begins && Math.Abs(place - (play.Def.Loop ? play.Previous - Math.Floor(play.Previous) : play.Previous)) <= Near)
        {
            return true;
        }

        double low = Math.Min(play.Previous, play.Position);
        double high = Math.Max(play.Previous, play.Position);
        double shift = play.Position >= play.Previous ? Near : -Near; // the moment itself is of the frame that reaches it
        if (!play.Def.Loop)
        {
            return place > low + shift && place <= high + shift;
        }

        return Math.Floor(high + shift - place) > Math.Floor(low + shift - place);
    }

    private void Advance(Machine machine, float dt, bool heard)
    {
        if (machine.States.Length == 0)
        {
            return;
        }

        if (machine.Active < 0)
        {
            machine.Active = machine.Start;
            Begin(machine.States[machine.Active], machine.States[machine.Active].Def.Offset);
            Tell(machine.States[machine.Active].Enter, heard);
        }

        foreach (AnimationTransitionDef transition in machine.Transitions)
        {
            if (CanBegin(machine, transition))
            {
                Begin(machine, transition, heard);
                break;
            }
        }

        Advance(machine.States[machine.Active], dt, heard);
        if (machine.Fade is { } fade)
        {
            machine.Elapsed += MathF.Abs(dt); // in a state that plays its graph backwards too
            if (machine.Elapsed >= fade.Duration)
            {
                machine.Fade = null;
                machine.Leaving = -1;
            }
            else if (machine.Leaving >= 0)
            {
                Advance(machine.States[machine.Leaving], dt, heard: false);
            }
        }
    }

    private bool CanBegin(Machine machine, AnimationTransitionDef transition)
    {
        TransitionInterrupt allowed = machine.Fade?.Interrupt ?? TransitionInterrupt.Target;
        int from = machine.Active;
        if (transition.From == AnimationTransitionDef.AnyState)
        {
            if (allowed == TransitionInterrupt.None || transition.To == machine.Active)
            {
                return false;
            }
        }
        else if (transition.From == machine.Active)
        {
            if ((allowed & TransitionInterrupt.Target) == 0)
            {
                return false;
            }
        }
        else if (machine.Fade is not null && transition.From == machine.Leaving && transition.To != machine.Active && (allowed & TransitionInterrupt.Source) != 0)
        {
            from = machine.Leaving;
        }
        else
        {
            return false;
        }

        if (transition.Exit is { } exit && Progress(machine.States[from]) < exit - Near)
        {
            return false;
        }

        for (int i = 0; i < transition.Conditions.Count; i++)
        {
            AnimationConditionDef condition = transition.Conditions[i];
            if (!Holds(_values[condition.Parameter], condition.Compare, condition.Value))
            {
                return false;
            }
        }

        return true;
    }

    private void Begin(Machine machine, AnimationTransitionDef transition, bool heard)
    {
        // A transition that is interrupted is left from the pose it had got to, which stays as it is. So is a state that is entered again: it cannot be in two places.
        if (machine.Fade is not null || transition.To == machine.Active)
        {
            if (transition.Duration > 0f)
            {
                AnimationPose frozen = Spare();
                Pose(machine, frozen);
                (machine.Frozen ??= AnimationPose.FromRestPose(_skin!)).CopyFrom(frozen);
                (machine.Frozen.RootTravel, machine.Frozen.RootTurn) = (Vector3.Zero, 0f);
                _spareUsed--;
            }

            machine.Leaving = -1;
        }
        else
        {
            machine.Leaving = machine.Active;
        }

        Play left = machine.States[machine.Active];
        double played = transition.Sync ? Progress(left) : 0;
        Tell(left.Leave, heard);
        machine.Active = transition.To;
        machine.Fade = transition.Duration > 0f ? transition : null;
        machine.Elapsed = 0f;
        Play entered = machine.States[transition.To];
        Begin(entered, entered.Def.Offset + played - Math.Floor(played));
        Tell(entered.Enter, heard);
        for (int i = 0; i < transition.Conditions.Count; i++)
        {
            int parameter = transition.Conditions[i].Parameter;
            _usedTriggers[parameter] |= _graph.Parameters[parameter].Type == GraphParameterType.Trigger;
        }
    }

    private void Tell(GraphEvent[] events, bool heard)
    {
        if (heard && _onEvent is not null)
        {
            foreach (GraphEvent item in events)
            {
                _onEvent(item.Name);
            }
        }
    }

    // A state that is entered begins at its start, with everything in the graph it plays.
    private void Begin(Play play, double offset)
    {
        play.Begin(offset);
        if (play.Def.Graph >= 0)
        {
            Restart(play.Def.Graph, offset);
        }
    }

    private void Restart(int index, double offset)
    {
        if (index < 0)
        {
            return;
        }

        Node node = _nodes[index];
        if (node.Machine is { } machine)
        {
            machine.Active = -1;
            machine.Leaving = -1;
            machine.Fade = null;
            return;
        }

        node.Position = offset;
        node.Play?.Begin(node.Play.Def.Offset + offset);
        Restart(node.InputA, offset);
        Restart(node.InputB, offset);
        foreach ((_, int input) in node.Entries)
        {
            Restart(input, offset);
        }
    }

    // How much of a state or of what a node plays has played since its start, in lengths.
    private double Progress(Play play) => play.Def.Graph >= 0 ? Progress(play.Def.Graph) : play.Progress;

    private double Progress(int index)
    {
        if (index < 0)
        {
            return 1;
        }

        Node node = _nodes[index];
        return node.Kind switch
        {
            NodeKind.Clip => node.Play!.Progress,
            NodeKind.StateMachine => node.Machine is { Active: >= 0 } machine ? Progress(machine.States[machine.Active]) : 0,
            NodeKind.Lerp or NodeKind.Blend1D or NodeKind.Blend2D when node.Sync && Length(index) > 0f => node.Position,
            NodeKind.Lerp or NodeKind.Blend1D or NodeKind.Blend2D => Progress(node.Loudest),
            NodeKind.Slot or NodeKind.Release => Progress(node.InputA),
            _ => Progress(node.A),
        };
    }

    private static bool Holds(float actual, TransitionCompare compare, float target) => compare switch
    {
        TransitionCompare.Greater => actual > target,
        TransitionCompare.GreaterOrEqual => actual >= target,
        TransitionCompare.Less => actual < target,
        TransitionCompare.LessOrEqual => actual <= target,
        TransitionCompare.Equal => MathF.Abs(actual - target) <= 1e-4f,
        TransitionCompare.NotEqual => MathF.Abs(actual - target) > 1e-4f,
        _ => false,
    };

    // ---- The second pass: the pose --------------------------------------------------------------------------------------------------

    private AnimationPose Spare()
    {
        if (_spareUsed == _spare.Count)
        {
            _spare.Add(AnimationPose.FromRestPose(_skin!));
        }

        return _spare[_spareUsed++];
    }

    private void Pose(int index, AnimationPose pose)
    {
        if (index < 0)
        {
            pose.ResetToRestPose(_skin!);
            return;
        }

        Node node = _nodes[index];
        switch (node.Kind)
        {
            case NodeKind.Clip:
                Pose(node.Play!, pose);
                break;

            case NodeKind.Slot:
                Pose(node.InputA, pose);
                if (!_atStart) // what a layer does away from its start has the action in it
                {
                    Actions?.Show(node.Slot, pose, new ActionPlace(node.Mask, node.Adds, node.FromRest, node.InCharacter), RootJointIndex, _path);
                }

                break;

            case NodeKind.Release:
                Pose(node.InputA, pose);
                if (node.Goal >= 0)
                {
                    float amount = node.Parameter >= 0 ? _values[node.Parameter] : node.Weight;
                    pose.Releases = pose.Releases.WithElement(node.Goal, Math.Max(pose.Releases[node.Goal], float.IsFinite(amount) ? Math.Clamp(amount, 0f, 1f) : 0f));
                }

                break;

            case NodeKind.StateMachine:
                Pose(node.Machine!, pose);
                break;

            case NodeKind.Lerp or NodeKind.Blend1D or NodeKind.Blend2D or NodeKind.Layer:
                if (node.MixC >= 1f)
                {
                    Pose(node.C, pose);
                    break;
                }

                if (node.Mix <= 0f)
                {
                    Pose(node.A, pose);
                }
                else if (node.Mix >= 1f && node.Mask is null && !node.Adds)
                {
                    Pose(node.B, pose);
                }
                else
                {
                    Pose(node.A, pose);
                    AnimationPose other = Spare();
                    Pose(node.B, other);
                    if (node.Adds)
                    {
                        Add(node, pose, other);
                    }
                    else if (node.InCharacter)
                    {
                        _layers!.BlendInCharacter(pose, other, node.Mix, node.Mask, RootJointIndex);
                    }
                    else
                    {
                        PoseBlender.Blend(pose, other, node.Mix, pose, node.Mask, RootJointIndex);
                    }

                    _spareUsed--;
                }

                if (node.MixC > 0f)
                {
                    AnimationPose third = Spare();
                    Pose(node.C, third);
                    PoseBlender.Blend(pose, third, node.MixC, pose, null, RootJointIndex);
                    _spareUsed--;
                }

                break;

            default:
                pose.ResetToRestPose(_skin!);
                break;
        }
    }

    // Adds what a layer does away from the rest pose, or from where its clips start: those are the same clips, mixed as they are now.
    private void Add(Node node, AnimationPose pose, AnimationPose layer)
    {
        AnimationPose from = Spare();
        if (node.FromRest)
        {
            from.ResetToRestPose(_skin!);
        }
        else
        {
            bool before = _atStart;
            _atStart = true;
            Pose(node.B, from);
            _atStart = before;
        }

        _layers!.Add(pose, layer, from, node.Mix, node.Mask, RootJointIndex, node.InCharacter);
        _spareUsed--;
    }

    private void Pose(Machine machine, AnimationPose pose)
    {
        if (machine.Active < 0)
        {
            pose.ResetToRestPose(_skin!);
            return;
        }

        Pose(machine.States[machine.Active], pose);
        if (machine.Fade is not { } fade)
        {
            return;
        }

        float share = Shape(fade.Curve, machine.Elapsed / fade.Duration);
        if (machine.Leaving < 0)
        {
            PoseBlender.Blend(machine.Frozen!, pose, share, pose);
            return;
        }

        AnimationPose leaving = Spare();
        Pose(machine.States[machine.Leaving], leaving);
        PoseBlender.Blend(leaving, pose, share, pose);
        _spareUsed--;
    }

    private static float Shape(TransitionCurve curve, float x) => curve switch
    {
        TransitionCurve.Smooth => x * x * (3f - (2f * x)),
        TransitionCurve.EaseIn => x * x,
        TransitionCurve.EaseOut => x * (2f - x),
        _ => x,
    };

    // The pose of a state or of a clip node, with its sides changed when it says so.
    private void Pose(Play play, AnimationPose pose)
    {
        if (!play.Def.Mirror)
        {
            PoseAsIs(play, pose);
            return;
        }

        AnimationPose other = Spare();
        PoseAsIs(play, other);
        _mirror!.Apply(other, pose);
        _spareUsed--;
    }

    // The pose of a clip that played from one place to another. With root motion the root stays where the clip starts and what it moved by goes with the pose, whole loops included.
    private void PoseAsIs(Play play, AnimationPose pose)
    {
        SkinData skin = _skin!;
        if (play.Def.Graph >= 0)
        {
            Pose(play.Def.Graph, pose);
            return;
        }

        if (play.Clip is not { } clip)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        pose.Releases = default;
        if (_atStart)
        {
            AnimationSampler.Sample(clip, skin, 0f, pose, loop: false);
            (pose.RootTravel, pose.RootTurn) = (Vector3.Zero, 0f);
            return;
        }

        AnimationSampler.Sample(clip, skin, TimeAt(play, play.Position, clip), pose, play.Def.Loop);
        _path?.Take(clip, pose, play.Previous, play.Position, play.Def.Loop);
    }

    private static float TimeAt(Play play, double position, AnimationClipData clip) => (float)((play.Def.Loop ? position - Math.Floor(position) : position) * clip.Duration);
}

/// <summary>What a state machine of an <see cref="AnimationGraphInstance"/> is doing.</summary>
/// <param name="State">The state it is in, or goes to.</param>
/// <param name="Played">How much of the state has played: 1 is its whole length, 2 two loops.</param>
public readonly record struct StateMachineStatus(AnimationStateDef State, float Played)
{
    /// <summary>The place of the transition that goes on in <see cref="CompiledAnimNode.Transitions"/>, or -1.</summary>
    public int Transition { get; init; } = -1;

    /// <summary>The state that is left by the transition that goes on. Null when there is none, and when the transition interrupted another: it then leaves the pose of that moment.</summary>
    public AnimationStateDef? Leaving { get; init; }

    /// <summary>How much of <see cref="State"/> shows, from 0 when a transition begins to 1.</summary>
    public float Shows { get; init; } = 1f;
}
