using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.FileSystem;

namespace Weft.Rendering.Animation;

/// <summary>
/// Per-entity runtime evaluator for a <see cref="CompiledAnimationGraph"/>.
/// Holds parameter values, per-node playback timers, state-machine crossfade state, and root motion.
/// </summary>
public sealed class AnimationGraphInstance
{
    private readonly CompiledAnimationGraph _graph;
    private readonly Dictionary<string, float> _parameters = new(StringComparer.Ordinal);
    private readonly BoundNode[] _nodes;
    private readonly float[] _nodeTimes;
    private readonly float[] _weights;
    private readonly bool[] _needed;
    private readonly StateMachineRuntime?[] _stateMachines;
    private readonly AnimationPose[] _nodePoses;
    private AnimationPose? _scratchPose;
    private SkinData? _skin;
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
        Layer,
        StateMachine,
        Output,
    }

    /// <summary>A node with what its properties name looked up in the model it plays on: the clips, the joints of its mask.</summary>
    private sealed class BoundNode
    {
        public NodeKind Kind;

        /// <summary>The nodes of its first two inputs, -1 for one that is not connected.</summary>
        public int A = -1;
        public int B = -1;
        public BoundClip Clip;
        public string Param = string.Empty;
        public float Weight;
        public bool[]? Mask;
        public (float Threshold, int Node)[] Entries = [];
        public BoundClip[] States = [];
        public (int From, int To, AnimationTransitionDef Rule)[] Transitions = [];
        public int DefaultState;
    }

    private readonly record struct BoundClip(AnimationClipData? Data, bool Loop, float Speed, AnimationEventDef[] Events);

    private sealed class StateMachineRuntime
    {
        public int ActiveState;
        public float ActiveTime;
        public bool Entered = true;
        public int FromState = -1;
        public float FromTime;
        public float BlendElapsed;
        public float BlendDuration;
    }

    /// <summary>Creates a runtime instance for <paramref name="graph"/>.</summary>
    /// <param name="graph">The graph.</param>
    /// <param name="library">Where the clips of other files that the graph names (<c>res://anims/walk.glb#Walk</c>) are; without it only the clips of the model are found.</param>
    public AnimationGraphInstance(CompiledAnimationGraph graph, AnimationLibrary? library = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        _graph = graph;
        _library = library;
        if (library is not null)
        {
            foreach (CompiledAnimNode node in graph.Nodes)
            {
                foreach (string clip in node.States.Select(static state => state.ClipName).Append(node.Properties.GetValueOrDefault("clip", "")))
                {
                    if (VfsPath.IsVirtual(clip) && !_shared.ContainsKey(clip) && library.TryLoad(clip, out uint id))
                    {
                        _shared[clip] = id;
                    }
                }
            }

            _sharedVersions = [.. _shared.Values.Select(static id => (id, -1))];
        }

        int count = graph.Nodes.Count;
        _nodes = new BoundNode[count];
        _nodeTimes = new float[count];
        _weights = new float[count];
        _needed = new bool[count];
        _stateMachines = new StateMachineRuntime?[count];
        _nodePoses = new AnimationPose[count];
    }

    /// <summary>Creates a runtime instance for <paramref name="graph"/> with the parameters of <paramref name="previous"/>.</summary>
    internal AnimationGraphInstance(CompiledAnimationGraph graph, AnimationLibrary library, AnimationGraphInstance? previous)
        : this(graph, library)
    {
        if (previous is not null)
        {
            _parameters = previous._parameters;
        }
    }

    /// <summary>
    /// Whether the translation of the root joint is taken out of the pose and given as <see cref="LastRootMotionDelta"/> instead: the root of each clip stays where the clip starts, and what the clips move it by, across the
    /// end of a loop too, is blended as their poses are.
    /// </summary>
    public bool RootMotion { get; set; }

    /// <summary>The joint root motion is taken from (default 0).</summary>
    public int RootJointIndex { get; set; }

    /// <summary>How far the most recent <see cref="Evaluate"/> moved the root joint, in the model's space (<see cref="RootMotion"/>).</summary>
    public Vector3 LastRootMotionDelta { get; private set; }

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

    /// <summary>Sets a float parameter used by blend nodes and state-machine transitions.</summary>
    public void SetParam(string name, float value)
    {
        if (!string.IsNullOrEmpty(name) && float.IsFinite(value))
        {
            _parameters[name] = value;
        }
    }

    /// <summary>Gets a float parameter value, or <c>0</c> if not set.</summary>
    public float GetParam(string name) =>
        !string.IsNullOrEmpty(name) && _parameters.TryGetValue(name, out float v) ? v : 0f;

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

        float dt = float.IsFinite(deltaSeconds) ? MathF.Max(deltaSeconds, 0f) : 0f;
        Bind(skin, clips);
        FindNeeded();
        for (int i = 0; i < _nodes.Length; i++)
        {
            BoundNode node = _nodes[i];
            AnimationPose pose = _nodePoses[i];
            switch (node.Kind)
            {
                case NodeKind.Clip:
                    float from = _nodeTimes[i];
                    _nodeTimes[i] = Advance(node.Clip, from, dt);
                    if (_needed[i])
                    {
                        SampleClip(node.Clip, skin, from, dt, _nodeTimes[i], pose);
                    }

                    break;

                case NodeKind.StateMachine:
                    EvaluateStateMachine(i, node, skin, dt, pose, onEvent);
                    break;

                case NodeKind.Lerp or NodeKind.Layer or NodeKind.Blend1D when _needed[i]:
                    EvaluateBlend(node, _weights[i], skin, pose);
                    break;

                case NodeKind.Output:
                    if (node.A >= 0)
                    {
                        output.CopyFrom(_nodePoses[node.A]);
                    }
                    else
                    {
                        output.ResetToRestPose(skin);
                    }

                    break;
            }
        }

        LastRootMotionDelta = HasRoot(skin) ? ToModel(output, skin, RootJointIndex, output.RootTravel) : Vector3.Zero;
    }

    private bool HasRoot(SkinData skin) => RootMotion && (uint)RootJointIndex < (uint)skin.Joints.Length;

    // A movement in the space the joint's translation is in, seen from the model: through the joints above it as the pose has them.
    private static Vector3 ToModel(AnimationPose pose, SkinData skin, int joint, Vector3 movement)
    {
        int guard = skin.Joints.Length;
        movement = Vector3.TransformNormal(movement, skin.Joints[joint].ParentTransform);
        for (int up = skin.Joints[joint].ParentIndex; (uint)up < (uint)skin.Joints.Length && guard-- > 0; up = skin.Joints[up].ParentIndex)
        {
            movement = Vector3.Transform(movement * pose.Scales[up], AnimationPose.NormalizeSafe(pose.Rotations[up]));
            movement = Vector3.TransformNormal(movement, skin.Joints[up].ParentTransform);
        }

        return movement;
    }

    // What the nodes' properties name is looked up when the graph meets a model, not in every frame.
    private void Bind(SkinData skin, IReadOnlyList<AnimationClipData> clips)
    {
        if (!SharedClipsChanged() && ReferenceEquals(_skin, skin) && ReferenceEquals(_clips, clips))
        {
            return;
        }

        if (_skin?.Joints.Length != skin.Joints.Length)
        {
            for (int i = 0; i < _nodePoses.Length; i++)
            {
                _nodePoses[i] = AnimationPose.FromRestPose(skin);
            }

            _scratchPose = AnimationPose.FromRestPose(skin);
        }

        _skin = skin;
        _clips = clips;
        for (int i = 0; i < _nodes.Length; i++)
        {
            _nodes[i] = Bind(_graph.Nodes[i], skin, clips);
        }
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

    private AnimationClipData? FindClip(IReadOnlyList<AnimationClipData> clips, string name, SkinData skin) =>
        _shared.TryGetValue(name, out uint id) ? _library!.ClipFor(id, skin) : FindClip(clips, name);

    private BoundNode Bind(CompiledAnimNode node, SkinData skin, IReadOnlyList<AnimationClipData> clips)
    {
        string Text(string name) => node.Properties.TryGetValue(name, out string? value) ? value : string.Empty;
        float Number(string name, float fallback) => float.TryParse(Text(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
        int Input(int index) => index < node.InputNodeIndices.Length ? node.InputNodeIndices[index] : -1;

        var bound = new BoundNode { A = Input(0), B = Input(1), Param = Text("param") };
        switch (node.Type)
        {
            case "clip.sample":
                bound.Kind = NodeKind.Clip;
                bound.Clip = new BoundClip(FindClip(clips, Text("clip"), skin), !bool.TryParse(Text("loop"), out bool loop) || loop, Number("speed", 1f), []);
                break;

            case "blend.lerp":
                bound.Kind = NodeKind.Lerp;
                bound.Weight = Number("weight", 0.5f);
                break;

            case "blend.additive":
                bound.Kind = NodeKind.Layer;
                bound.Weight = Number("weight", 1f);
                int maskRoot = Text("maskJoint") is { Length: > 0 } joint ? skin.FindJoint(joint) : -1;
                if (maskRoot >= 0)
                {
                    bound.Mask = new bool[skin.Joints.Length];
                    for (int j = 0; j < bound.Mask.Length; j++)
                    {
                        bound.Mask[j] = skin.IsInSubtree(j, maskRoot);
                    }
                }

                break;

            case "blend.1d":
                bound.Kind = NodeKind.Blend1D;
                bound.Entries = [.. node.InputNodeIndices.Zip(node.Thresholds, static (input, threshold) => (Threshold: threshold, Node: input)).Where(static entry => entry.Node >= 0).OrderBy(static entry => entry.Threshold)];
                break;

            case "state.machine":
                bound.Kind = NodeKind.StateMachine;
                bound.States = [.. node.States.Select(state =>
                {
                    AnimationClipData? clip = FindClip(clips, state.ClipName, skin);
                    return new BoundClip(clip, state.Loop, state.Speed, clip is null ? [] : [.. node.Events.Where(e => e.ClipName == clip.Name || e.ClipName == state.ClipName)]);
                })];
                bound.DefaultState = Math.Max(0, FindState(node.States, Text("defaultState")));
                bound.Transitions = [.. node.Transitions
                    .Select(rule => (From: rule.FromState == "*" ? AnyState : FindState(node.States, rule.FromState), To: FindState(node.States, rule.ToState), Rule: rule))
                    .Where(static transition => transition.From != -1 && transition.To != -1)];
                break;

            case "output.pose":
                bound.Kind = NodeKind.Output;
                break;
        }

        return bound;
    }

    private const int AnyState = -2;

    // Which nodes show in the output with the parameters as they are, from the output down: a clip that has no weight only keeps its time. What a blend mixes is decided here too.
    private void FindNeeded()
    {
        Array.Clear(_needed);
        for (int i = _nodes.Length - 1; i >= 0; i--)
        {
            BoundNode node = _nodes[i];
            if (node.Kind == NodeKind.Output)
            {
                Need(node.A);
                continue;
            }

            if (!_needed[i])
            {
                continue;
            }

            if (node.Kind == NodeKind.Blend1D)
            {
                (node.A, node.B, _weights[i]) = Place(node.Entries, GetParam(node.Param));
            }
            else if (node.Kind is NodeKind.Lerp or NodeKind.Layer)
            {
                float weight = node.Param.Length > 0 && _parameters.TryGetValue(node.Param, out float value) ? value : node.Weight;
                _weights[i] = node.A < 0 ? 1f : node.B < 0 ? 0f : Math.Clamp(weight, 0f, 1f);
            }
            else
            {
                continue;
            }

            if (_weights[i] < 1f || node.Mask is not null)
            {
                Need(node.A);
            }

            if (_weights[i] > 0f)
            {
                Need(node.B);
            }
        }
    }

    private void Need(int node)
    {
        if (node >= 0)
        {
            _needed[node] = true;
        }
    }

    // The two inputs of a 1D blend the parameter is between, and how far.
    private static (int A, int B, float Weight) Place((float Threshold, int Node)[] entries, float x)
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

    private static float Advance(in BoundClip clip, float time, float dt) =>
        clip.Data is { Duration: > 0f } data ? AnimationSampler.WrapTime(time + (dt * clip.Speed), data.Duration, clip.Loop) : 0f;

    // The pose of a clip that played from one time to another. With root motion the root stays where the clip starts and what it moved by goes with the pose, whole loops included.
    private void SampleClip(in BoundClip clip, SkinData skin, float from, float dt, float to, AnimationPose pose)
    {
        if (clip.Data is not { } data)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        AnimationSampler.Sample(data, skin, to, pose, clip.Loop);
        if (HasRoot(skin))
        {
            Vector3 start = AnimationSampler.SampleTranslation(data, skin, RootJointIndex, 0f);
            pose.RootTravel = pose.Translations[RootJointIndex] - AnimationSampler.SampleTranslation(data, skin, RootJointIndex, from);
            if (clip.Loop && data.Duration > 0f)
            {
                float loops = MathF.Floor((from + (dt * clip.Speed)) / data.Duration);
                pose.RootTravel += loops * (AnimationSampler.SampleTranslation(data, skin, RootJointIndex, data.Duration) - start);
            }

            pose.Translations[RootJointIndex] = start;
        }
    }

    private void EvaluateBlend(BoundNode node, float weight, SkinData skin, AnimationPose pose)
    {
        if (node.A < 0 && node.B < 0)
        {
            pose.ResetToRestPose(skin);
        }
        else if (weight >= 1f && (node.Mask is null || node.A < 0))
        {
            pose.CopyFrom(_nodePoses[node.B]);
        }
        else if (weight <= 0f)
        {
            pose.CopyFrom(_nodePoses[node.A]);
        }
        else
        {
            PoseBlender.Blend(_nodePoses[node.A], _nodePoses[node.B], weight, pose, node.Mask, RootJointIndex);
        }
    }

    private void EvaluateStateMachine(int nodeIndex, BoundNode node, SkinData skin, float dt, AnimationPose pose, Action<string>? onEvent)
    {
        if (node.States.Length == 0)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        StateMachineRuntime sm = _stateMachines[nodeIndex] ??= new StateMachineRuntime { ActiveState = node.DefaultState };
        foreach ((int from, int to, AnimationTransitionDef rule) in node.Transitions)
        {
            if ((from == AnyState || from == sm.ActiveState) && to != sm.ActiveState && EvaluateCondition(GetParam(rule.ParamName), rule.Compare, rule.Value))
            {
                sm.FromState = sm.ActiveState;
                sm.FromTime = sm.ActiveTime;
                sm.ActiveState = to;
                sm.ActiveTime = 0f;
                sm.Entered = true;
                sm.BlendElapsed = 0f;
                sm.BlendDuration = rule.Duration;
                break;
            }
        }

        BoundClip active = node.States[sm.ActiveState];
        float previous = sm.ActiveTime;
        sm.ActiveTime = Advance(active, previous, dt);
        bool entered = sm.Entered;
        sm.Entered = false;
        if (_needed[nodeIndex])
        {
            SampleClip(active, skin, previous, dt, sm.ActiveTime, pose);
        }

        if (sm.BlendDuration > 0f && sm.FromState >= 0)
        {
            BoundClip leaving = node.States[sm.FromState];
            float leavingFrom = sm.FromTime;
            sm.FromTime = Advance(leaving, leavingFrom, dt);
            sm.BlendElapsed += dt;
            if (sm.BlendElapsed >= sm.BlendDuration)
            {
                sm.BlendDuration = 0f;
                sm.FromState = -1;
            }
            else if (_needed[nodeIndex])
            {
                SampleClip(leaving, skin, leavingFrom, dt, sm.FromTime, _scratchPose!);
                PoseBlender.Blend(_scratchPose!, pose, sm.BlendElapsed / sm.BlendDuration, pose);
            }
        }

        if (onEvent is not null && active.Data is { } clip)
        {
            foreach (AnimationEventDef evt in active.Events)
            {
                if (Crosses(evt.Time, previous, sm.ActiveTime, dt * active.Speed, clip.Duration, entered))
                {
                    onEvent(evt.EventName);
                }
            }
        }
    }

    // Whether a clip that played by `delta` from `previous` to `next` came past `time`, in either direction and across the end of a loop. A state that is entered begins at a time nothing has played yet, so that one counts too.
    private static bool Crosses(float time, float previous, float next, float delta, float duration, bool entered)
    {
        if (!(time >= 0f && time <= duration))
        {
            return false;
        }

        if (entered && time == previous)
        {
            return true;
        }

        if (delta > 0f)
        {
            return next < previous || (next == previous && delta >= duration) ? time > previous || time <= next : time > previous && time <= next;
        }

        return delta < 0f && (next > previous || (next == previous && -delta >= duration) ? time < previous || time >= next : time < previous && time >= next);
    }

    private static bool EvaluateCondition(float actual, TransitionCompare cmp, float target) => cmp switch
    {
        TransitionCompare.Greater => actual > target,
        TransitionCompare.GreaterOrEqual => actual >= target,
        TransitionCompare.Less => actual < target,
        TransitionCompare.LessOrEqual => actual <= target,
        TransitionCompare.Equal => MathF.Abs(actual - target) <= 1e-4f,
        TransitionCompare.NotEqual => MathF.Abs(actual - target) > 1e-4f,
        _ => false,
    };

    private static int FindState(IReadOnlyList<AnimationStateDef> states, string name)
    {
        for (int i = 0; i < states.Count; i++)
        {
            if (string.Equals(states[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static AnimationClipData? FindClip(IReadOnlyList<AnimationClipData> clips, string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        for (int i = 0; i < clips.Count; i++)
        {
            if (string.Equals(clips[i].Name, name, StringComparison.Ordinal))
            {
                return clips[i];
            }
        }

        return null;
    }
}
