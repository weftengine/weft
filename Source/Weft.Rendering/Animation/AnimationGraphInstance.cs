using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>
/// Per-entity runtime evaluator for a <see cref="CompiledAnimationGraph"/>.
/// Holds parameter values, per-node playback timers, state-machine crossfade state, and root-motion tracking.
/// </summary>
public sealed class AnimationGraphInstance
{
    private readonly CompiledAnimationGraph _graph;
    private readonly Dictionary<string, float> _parameters = new(StringComparer.Ordinal);
    private readonly float[] _nodeTimes;
    private readonly StateMachineRuntime?[] _stateMachines;
    private AnimationPose[] _nodePoses;
    private AnimationPose? _scratchPose;
    private int _jointCount = -1;
    private bool _hasPrevRoot;
    private Vector3 _prevRoot;

    private sealed class StateMachineRuntime
    {
        public int ActiveState;
        public float ActiveTime;
        public int FromState = -1;
        public float FromTime;
        public float BlendElapsed;
        public float BlendDuration;
        public bool Initialized;
    }

    /// <summary>Creates a runtime instance for <paramref name="graph"/>.</summary>
    public AnimationGraphInstance(CompiledAnimationGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        _graph = graph;
        _nodeTimes = new float[graph.Nodes.Count];
        _stateMachines = new StateMachineRuntime?[graph.Nodes.Count];
        _nodePoses = new AnimationPose[graph.Nodes.Count];
    }

    /// <summary>Whether root-joint translation is extracted into <see cref="LastRootMotionDelta"/> and zeroed on the pose.</summary>
    public bool RootMotion { get; set; }

    /// <summary>Joint index used for root-motion extraction (default 0).</summary>
    public int RootJointIndex { get; set; }

    /// <summary>Root-joint translation delta, in the model's space, extracted during the most recent <see cref="Evaluate"/> call.</summary>
    public Vector3 LastRootMotionDelta { get; private set; }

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
        EnsurePoses(skin);

        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            CompiledAnimNode node = _graph.Nodes[i];
            AnimationPose pose = _nodePoses[i];

            switch (node.Type)
            {
                case "clip.sample":
                    EvaluateClipSample(i, node, skin, clips, dt, pose);
                    break;

                case "blend.lerp":
                    EvaluateBlendLerp(node, skin, pose);
                    break;

                case "blend.1d":
                    EvaluateBlend1D(node, skin, pose);
                    break;

                case "blend.additive":
                    EvaluateLayerBlend(node, skin, pose);
                    break;

                case "state.machine":
                    EvaluateStateMachine(i, node, skin, clips, dt, pose, onEvent);
                    break;

                case "output.pose":
                    if (node.InputNodeIndices.Length > 0 && node.InputNodeIndices[0] >= 0)
                    {
                        CopyPose(_nodePoses[node.InputNodeIndices[0]], output);
                    }
                    else
                    {
                        output.ResetToRestPose(skin);
                    }

                    break;
            }
        }

        if (RootMotion && RootJointIndex >= 0 && RootJointIndex < output.JointCount)
        {
            Vector3 current = output.Translations[RootJointIndex];
            LastRootMotionDelta = _hasPrevRoot ? Vector3.TransformNormal(current - _prevRoot, skin.Joints[RootJointIndex].ParentTransform) : Vector3.Zero;
            _prevRoot = current;
            _hasPrevRoot = true;
            output.Translations[RootJointIndex] = Vector3.Zero;
        }
        else
        {
            LastRootMotionDelta = Vector3.Zero;
            _hasPrevRoot = false;
        }
    }

    private void EnsurePoses(SkinData skin)
    {
        if (_jointCount == skin.Joints.Length)
        {
            return;
        }

        _jointCount = skin.Joints.Length;
        for (int i = 0; i < _nodePoses.Length; i++)
        {
            _nodePoses[i] = AnimationPose.FromRestPose(skin);
        }

        _scratchPose = AnimationPose.FromRestPose(skin);
    }

    private void EvaluateClipSample(int nodeIndex, CompiledAnimNode node, SkinData skin, IReadOnlyList<AnimationClipData> clips, float dt, AnimationPose pose)
    {
        string clipName = node.Properties.TryGetValue("clip", out string? c) ? c : string.Empty;
        AnimationClipData? clip = FindClip(clips, clipName);
        if (clip is null)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        bool loop = !node.Properties.TryGetValue("loop", out string? l) || !bool.TryParse(l, out bool parsedLoop) || parsedLoop;
        float speed = node.Properties.TryGetValue("speed", out string? s) && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedSpeed) ? parsedSpeed : 1f;
        _nodeTimes[nodeIndex] = AdvanceTime(_nodeTimes[nodeIndex], dt * speed, clip.Duration, loop);
        AnimationSampler.Sample(clip, skin, _nodeTimes[nodeIndex], pose, loop);
    }

    private void EvaluateBlendLerp(CompiledAnimNode node, SkinData skin, AnimationPose pose)
    {
        int aIdx = node.InputNodeIndices.Length > 0 ? node.InputNodeIndices[0] : -1;
        int bIdx = node.InputNodeIndices.Length > 1 ? node.InputNodeIndices[1] : -1;
        if (aIdx < 0 && bIdx < 0)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        if (aIdx < 0)
        {
            CopyPose(_nodePoses[bIdx], pose);
            return;
        }

        if (bIdx < 0)
        {
            CopyPose(_nodePoses[aIdx], pose);
            return;
        }

        float w = ResolveWeight(node, 0.5f);
        PoseBlender.Blend(_nodePoses[aIdx], _nodePoses[bIdx], w, pose);
    }

    private void EvaluateBlend1D(CompiledAnimNode node, SkinData skin, AnimationPose pose)
    {
        int maxInputs = Math.Min(node.InputNodeIndices.Length, node.Thresholds.Length);
        Span<(float Threshold, int NodeIndex)> entries = stackalloc (float, int)[4];
        int count = 0;
        for (int i = 0; i < maxInputs && count < 4; i++)
        {
            if (node.InputNodeIndices[i] >= 0)
            {
                entries[count++] = (node.Thresholds[i], node.InputNodeIndices[i]);
            }
        }

        if (count == 0)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        if (count == 1)
        {
            CopyPose(_nodePoses[entries[0].NodeIndex], pose);
            return;
        }

        // Insertion sort by threshold.
        for (int i = 1; i < count; i++)
        {
            var key = entries[i];
            int j = i - 1;
            while (j >= 0 && entries[j].Threshold > key.Threshold)
            {
                entries[j + 1] = entries[j];
                j--;
            }

            entries[j + 1] = key;
        }

        string param = node.Properties.TryGetValue("param", out string? p) ? p : string.Empty;
        float x = GetParam(param);
        if (x <= entries[0].Threshold)
        {
            CopyPose(_nodePoses[entries[0].NodeIndex], pose);
            return;
        }

        if (x >= entries[count - 1].Threshold)
        {
            CopyPose(_nodePoses[entries[count - 1].NodeIndex], pose);
            return;
        }

        for (int i = 0; i < count - 1; i++)
        {
            float t0 = entries[i].Threshold;
            float t1 = entries[i + 1].Threshold;
            if (x <= t1)
            {
                float span = t1 - t0;
                float alpha = span > 1e-6f ? (x - t0) / span : 0f;
                PoseBlender.Blend(_nodePoses[entries[i].NodeIndex], _nodePoses[entries[i + 1].NodeIndex], alpha, pose);
                return;
            }
        }
    }

    private void EvaluateLayerBlend(CompiledAnimNode node, SkinData skin, AnimationPose pose)
    {
        int baseIdx = node.InputNodeIndices.Length > 0 ? node.InputNodeIndices[0] : -1;
        int layerIdx = node.InputNodeIndices.Length > 1 ? node.InputNodeIndices[1] : -1;
        if (baseIdx < 0 && layerIdx < 0)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        if (baseIdx < 0)
        {
            CopyPose(_nodePoses[layerIdx], pose);
            return;
        }

        if (layerIdx < 0)
        {
            CopyPose(_nodePoses[baseIdx], pose);
            return;
        }

        float w = ResolveWeight(node, 1f);
        string maskJoint = node.Properties.TryGetValue("maskJoint", out string? mj) ? mj : string.Empty;
        int maskIndex = string.IsNullOrEmpty(maskJoint) ? -1 : skin.FindJoint(maskJoint);
        if (maskIndex < 0)
        {
            PoseBlender.Blend(_nodePoses[baseIdx], _nodePoses[layerIdx], w, pose);
            return;
        }

        AnimationPose basePose = _nodePoses[baseIdx];
        AnimationPose layerPose = _nodePoses[layerIdx];
        CopyPose(basePose, pose);

        int n = Math.Min(pose.JointCount, skin.Joints.Length);
        for (int j = 0; j < n; j++)
        {
            if (!IsInSubtree(skin, j, maskIndex))
            {
                continue;
            }

            pose.Translations[j] = Vector3.Lerp(basePose.Translations[j], layerPose.Translations[j], w);
            pose.Scales[j] = Vector3.Lerp(basePose.Scales[j], layerPose.Scales[j], w);
            Quaternion qa = AnimationPose.NormalizeSafe(basePose.Rotations[j]);
            Quaternion qb = AnimationPose.NormalizeSafe(layerPose.Rotations[j]);
            if (Quaternion.Dot(qa, qb) < 0f)
            {
                qb = -qb;
            }

            pose.Rotations[j] = AnimationPose.NormalizeSafe(Quaternion.Slerp(qa, qb, w));
        }
    }

    private void EvaluateStateMachine(
        int nodeIndex,
        CompiledAnimNode node,
        SkinData skin,
        IReadOnlyList<AnimationClipData> clips,
        float dt,
        AnimationPose pose,
        Action<string>? onEvent)
    {
        if (node.States.Count == 0)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        StateMachineRuntime sm = _stateMachines[nodeIndex] ??= new StateMachineRuntime();
        if (!sm.Initialized)
        {
            sm.Initialized = true;
            string defName = node.Properties.TryGetValue("defaultState", out string? ds) ? ds : string.Empty;
            sm.ActiveState = Math.Max(0, FindState(node.States, defName));
            sm.ActiveTime = 0f;
        }

        AnimationStateDef active = node.States[sm.ActiveState];
        for (int t = 0; t < node.Transitions.Count; t++)
        {
            AnimationTransitionDef tr = node.Transitions[t];
            if (tr.FromState != "*" && tr.FromState != active.Name)
            {
                continue;
            }

            if (tr.ToState == active.Name)
            {
                continue;
            }

            if (EvaluateCondition(GetParam(tr.ParamName), tr.Compare, tr.Value))
            {
                int nextIdx = FindState(node.States, tr.ToState);
                if (nextIdx >= 0)
                {
                    sm.FromState = sm.ActiveState;
                    sm.FromTime = sm.ActiveTime;
                    sm.ActiveState = nextIdx;
                    sm.ActiveTime = 0f;
                    sm.BlendElapsed = 0f;
                    sm.BlendDuration = tr.Duration;
                    active = node.States[sm.ActiveState];
                    break;
                }
            }
        }

        AnimationClipData? activeClip = FindClip(clips, active.ClipName);
        if (activeClip is not null)
        {
            float prevTime = sm.ActiveTime;
            float nextTime = AdvanceTime(prevTime, dt * active.Speed, activeClip.Duration, active.Loop);
            sm.ActiveTime = nextTime;
            AnimationSampler.Sample(activeClip, skin, nextTime, pose, active.Loop);
            FireEvents(node.Events, activeClip.Name, prevTime, nextTime, dt * active.Speed, activeClip.Duration, active.Loop, onEvent);
        }
        else
        {
            pose.ResetToRestPose(skin);
        }

        if (sm.BlendDuration > 0f && sm.FromState >= 0 && sm.FromState < node.States.Count && _scratchPose is not null)
        {
            AnimationStateDef fromState = node.States[sm.FromState];
            AnimationClipData? fromClip = FindClip(clips, fromState.ClipName);
            if (fromClip is not null)
            {
                sm.FromTime = AdvanceTime(sm.FromTime, dt * fromState.Speed, fromClip.Duration, fromState.Loop);
                AnimationSampler.Sample(fromClip, skin, sm.FromTime, _scratchPose, fromState.Loop);
            }
            else
            {
                _scratchPose.ResetToRestPose(skin);
            }

            sm.BlendElapsed += dt;
            float w = Math.Clamp(sm.BlendElapsed / sm.BlendDuration, 0f, 1f);
            PoseBlender.Blend(_scratchPose, pose, w, pose);
            if (sm.BlendElapsed >= sm.BlendDuration)
            {
                sm.BlendDuration = 0f;
                sm.FromState = -1;
            }
        }
    }

    private float ResolveWeight(CompiledAnimNode node, float fallback)
    {
        if (node.Properties.TryGetValue("param", out string? param) && !string.IsNullOrEmpty(param) && _parameters.TryGetValue(param, out float pVal))
        {
            return Math.Clamp(pVal, 0f, 1f);
        }

        if (node.Properties.TryGetValue("weight", out string? wText) && float.TryParse(wText, NumberStyles.Float, CultureInfo.InvariantCulture, out float w))
        {
            return Math.Clamp(w, 0f, 1f);
        }

        return fallback;
    }

    private static void FireEvents(
        IReadOnlyList<AnimationEventDef> events,
        string clipName,
        float prevTime,
        float nextTime,
        float delta,
        float duration,
        bool loop,
        Action<string>? onEvent)
    {
        if (onEvent is null || events.Count == 0 || delta <= 0f || duration <= 0f)
        {
            return;
        }

        bool wrapped = loop && nextTime < prevTime;
        for (int i = 0; i < events.Count; i++)
        {
            AnimationEventDef evt = events[i];
            if (!string.Equals(evt.ClipName, clipName, StringComparison.Ordinal))
            {
                continue;
            }

            bool hit = wrapped
                ? (evt.Time > prevTime && evt.Time <= duration) || (evt.Time >= 0f && evt.Time <= nextTime)
                : (evt.Time > prevTime && evt.Time <= nextTime);
            if (hit)
            {
                onEvent(evt.EventName);
            }
        }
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

    private static float AdvanceTime(float current, float delta, float duration, bool loop)
    {
        if (duration <= 0f)
        {
            return 0f;
        }

        return AnimationSampler.WrapTime(current + delta, duration, loop);
    }

    private static bool IsInSubtree(SkinData skin, int jointIndex, int rootIndex)
    {
        int cursor = jointIndex;
        int guard = skin.Joints.Length;
        while (cursor >= 0 && cursor < skin.Joints.Length && guard-- > 0)
        {
            if (cursor == rootIndex)
            {
                return true;
            }

            cursor = skin.Joints[cursor].ParentIndex;
        }

        return false;
    }

    private static void CopyPose(AnimationPose src, AnimationPose dst)
    {
        int j = Math.Min(src.JointCount, dst.JointCount);
        Array.Copy(src.Translations, dst.Translations, j);
        Array.Copy(src.Rotations, dst.Rotations, j);
        Array.Copy(src.Scales, dst.Scales, j);
        int m = Math.Min(src.MorphWeightCount, dst.MorphWeightCount);
        if (m > 0)
        {
            Array.Copy(src.MorphWeights, dst.MorphWeights, m);
        }
    }
}
