using System;
using System.Numerics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>
/// Samples <see cref="AnimationClipData"/> channels into an <see cref="AnimationPose"/>.
/// Supports <see cref="AnimationInterpolation.Step"/>, <see cref="AnimationInterpolation.Linear"/>, and <see cref="AnimationInterpolation.CubicSpline"/>.
/// </summary>
public static class AnimationSampler
{
    /// <summary>Wraps or clamps <paramref name="time"/> to <c>[0, duration]</c>.</summary>
    public static float WrapTime(float time, float duration, bool loop)
    {
        if (duration <= 0f || !float.IsFinite(duration))
        {
            return 0f;
        }

        if (!float.IsFinite(time))
        {
            return 0f;
        }

        if (loop)
        {
            float wrapped = time % duration;
            return wrapped < 0f ? wrapped + duration : wrapped;
        }

        return Math.Clamp(time, 0f, duration);
    }

    /// <summary>
    /// How a clip moves a character with <see cref="RootMotion"/> from its start to <paramref name="time"/>: where to, in the space of the model, and how far it has turned to the left, in radians (less than half a turn each way). What its
    /// import settings keep in the pose is not in it. For tools: what plays the clip does this by itself.
    /// </summary>
    /// <param name="clip">The clip, bound to <paramref name="skin"/>.</param>
    /// <param name="skin">The skeleton.</param>
    /// <param name="joint">The joint that carries the body.</param>
    /// <param name="time">The second of the clip.</param>
    public static (Vector3 Travel, float Turn) SampleRootMotion(AnimationClipData clip, SkinData skin, int joint, float time)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(skin);
        RootStep step = new RootPath(skin, joint, RootMotionParts.All).Between(clip, 0f, time);
        return (step.Travel, step.Turn);
    }

    /// <summary>
    /// Evaluates <paramref name="clip"/> at <paramref name="time"/> into <paramref name="pose"/>.
    /// Unanimated joints are reset to <paramref name="skin"/>'s rest pose.
    /// </summary>
    public static void Sample(AnimationClipData clip, SkinData skin, float time, AnimationPose pose, bool loop = true)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(skin);
        ArgumentNullException.ThrowIfNull(pose);

        pose.ResetToRestPose(skin);
        float t = WrapTime(time, clip.Duration, loop);

        for (int c = 0; c < clip.Channels.Count; c++)
        {
            AnimationChannelData ch = clip.Channels[c];
            float[] times = ch.Times;
            float[] values = ch.Values;
            int stride = ch.ComponentsPerValue;
            if (times.Length == 0 || stride <= 0)
            {
                continue;
            }

            (int i0, int i1, float u, float dt) = FindBracket(times, t);
            int keyMultiplier = ch.Interpolation == AnimationInterpolation.CubicSpline ? 3 : 1;
            int maxKey = Math.Max(i0, i1);
            int requiredFloats = (maxKey * keyMultiplier + (keyMultiplier - 1) + 1) * stride;
            if (values.Length < requiredFloats)
            {
                continue;
            }

            switch (ch.Path)
            {
                case AnimationTargetPath.Translation:
                    if (ch.TargetIndex >= 0 && ch.TargetIndex < pose.JointCount && stride >= 3)
                    {
                        pose.Translations[ch.TargetIndex] = SampleVec3(ch.Interpolation, values, stride, i0, i1, u, dt);
                    }

                    break;

                case AnimationTargetPath.Scale:
                    if (ch.TargetIndex >= 0 && ch.TargetIndex < pose.JointCount && stride >= 3)
                    {
                        pose.Scales[ch.TargetIndex] = SampleVec3(ch.Interpolation, values, stride, i0, i1, u, dt);
                    }

                    break;

                case AnimationTargetPath.Rotation:
                    if (ch.TargetIndex >= 0 && ch.TargetIndex < pose.JointCount && stride >= 4)
                    {
                        pose.Rotations[ch.TargetIndex] = SampleQuat(ch.Interpolation, values, stride, i0, i1, u, dt);
                    }

                    break;

                case AnimationTargetPath.Weights:
                    int count = Math.Min(stride, pose.MorphWeightCount);
                    for (int w = 0; w < count; w++)
                    {
                        pose.MorphWeights[w] = SampleScalar(ch.Interpolation, values, stride, w, i0, i1, u, dt);
                    }

                    break;
            }
        }
    }

    /// <summary>The translation of joint <paramref name="joint"/> at <paramref name="time"/> (from 0 to the clip's duration): its rest translation when the clip does not move it.</summary>
    internal static Vector3 SampleTranslation(AnimationClipData clip, SkinData skin, int joint, float time)
    {
        for (int c = 0; c < clip.Channels.Count; c++)
        {
            AnimationChannelData ch = clip.Channels[c];
            if (ch.Path == AnimationTargetPath.Translation && ch.TargetIndex == joint && ch.Times.Length > 0 && ch.ComponentsPerValue >= 3)
            {
                (int i0, int i1, float u, float dt) = FindBracket(ch.Times, time);
                int values = ch.Interpolation == AnimationInterpolation.CubicSpline ? (i1 * 3) + 3 : i1 + 1;
                if (ch.Values.Length >= values * ch.ComponentsPerValue)
                {
                    return SampleVec3(ch.Interpolation, ch.Values, ch.ComponentsPerValue, i0, i1, u, dt);
                }
            }
        }

        return skin.Joints[joint].RestTranslation;
    }

    /// <summary>The same of its rotation.</summary>
    internal static Quaternion SampleRotation(AnimationClipData clip, SkinData skin, int joint, float time)
    {
        for (int c = 0; c < clip.Channels.Count; c++)
        {
            AnimationChannelData ch = clip.Channels[c];
            if (ch.Path == AnimationTargetPath.Rotation && ch.TargetIndex == joint && ch.Times.Length > 0 && ch.ComponentsPerValue >= 4)
            {
                (int i0, int i1, float u, float dt) = FindBracket(ch.Times, time);
                int values = ch.Interpolation == AnimationInterpolation.CubicSpline ? (i1 * 3) + 3 : i1 + 1;
                if (ch.Values.Length >= values * ch.ComponentsPerValue)
                {
                    return SampleQuat(ch.Interpolation, ch.Values, ch.ComponentsPerValue, i0, i1, u, dt);
                }
            }
        }

        return skin.Joints[joint].RestRotation;
    }

    private static (int I0, int I1, float U, float Dt) FindBracket(float[] times, float t)
    {
        int n = times.Length;
        if (n == 1 || t <= times[0])
        {
            return (0, 0, 0f, 0f);
        }

        if (t >= times[n - 1])
        {
            return (n - 1, n - 1, 0f, 0f);
        }

        int lo = 0;
        int hi = n - 1;
        while (lo + 1 < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (times[mid] <= t)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        float dt = times[hi] - times[lo];
        float u = dt > 1e-7f ? (t - times[lo]) / dt : 0f;
        return (lo, hi, u, dt);
    }

    private static Vector3 SampleVec3(AnimationInterpolation mode, float[] values, int stride, int i0, int i1, float u, float dt)
    {
        if (mode == AnimationInterpolation.Step || i0 == i1)
        {
            int o = (mode == AnimationInterpolation.CubicSpline ? (i0 * 3 + 1) : i0) * stride;
            return new Vector3(values[o], values[o + 1], values[o + 2]);
        }

        if (mode == AnimationInterpolation.CubicSpline)
        {
            int v0Off = (i0 * 3 + 1) * stride;
            int b0Off = (i0 * 3 + 2) * stride;
            int a1Off = (i1 * 3 + 0) * stride;
            int v1Off = (i1 * 3 + 1) * stride;

            var v0 = new Vector3(values[v0Off], values[v0Off + 1], values[v0Off + 2]);
            var b0 = new Vector3(values[b0Off], values[b0Off + 1], values[b0Off + 2]);
            var a1 = new Vector3(values[a1Off], values[a1Off + 1], values[a1Off + 2]);
            var v1 = new Vector3(values[v1Off], values[v1Off + 1], values[v1Off + 2]);

            float u2 = u * u;
            float u3 = u2 * u;
            float h00 = (2f * u3) - (3f * u2) + 1f;
            float h10 = u3 - (2f * u2) + u;
            float h01 = (-2f * u3) + (3f * u2);
            float h11 = u3 - u2;
            return (h00 * v0) + (h10 * dt * b0) + (h01 * v1) + (h11 * dt * a1);
        }

        int o0 = i0 * stride;
        int o1 = i1 * stride;
        return Vector3.Lerp(
            new Vector3(values[o0], values[o0 + 1], values[o0 + 2]),
            new Vector3(values[o1], values[o1 + 1], values[o1 + 2]),
            u);
    }

    private static Quaternion SampleQuat(AnimationInterpolation mode, float[] values, int stride, int i0, int i1, float u, float dt)
    {
        if (mode == AnimationInterpolation.Step || i0 == i1)
        {
            int o = (mode == AnimationInterpolation.CubicSpline ? (i0 * 3 + 1) : i0) * stride;
            return AnimationPose.NormalizeSafe(new Quaternion(values[o], values[o + 1], values[o + 2], values[o + 3]));
        }

        if (mode == AnimationInterpolation.CubicSpline)
        {
            int v0Off = (i0 * 3 + 1) * stride;
            int b0Off = (i0 * 3 + 2) * stride;
            int a1Off = (i1 * 3 + 0) * stride;
            int v1Off = (i1 * 3 + 1) * stride;

            var v0 = new Quaternion(values[v0Off], values[v0Off + 1], values[v0Off + 2], values[v0Off + 3]);
            var b0 = new Quaternion(values[b0Off], values[b0Off + 1], values[b0Off + 2], values[b0Off + 3]);
            var a1 = new Quaternion(values[a1Off], values[a1Off + 1], values[a1Off + 2], values[a1Off + 3]);
            var v1 = new Quaternion(values[v1Off], values[v1Off + 1], values[v1Off + 2], values[v1Off + 3]);

            float u2 = u * u;
            float u3 = u2 * u;
            float h00 = (2f * u3) - (3f * u2) + 1f;
            float h10 = u3 - (2f * u2) + u;
            float h01 = (-2f * u3) + (3f * u2);
            float h11 = u3 - u2;
            Quaternion q = (v0 * h00) + (b0 * (h10 * dt)) + (v1 * h01) + (a1 * (h11 * dt));
            return AnimationPose.NormalizeSafe(q);
        }

        int o0 = i0 * stride;
        int o1 = i1 * stride;
        Quaternion q0 = AnimationPose.NormalizeSafe(new Quaternion(values[o0], values[o0 + 1], values[o0 + 2], values[o0 + 3]));
        Quaternion q1 = AnimationPose.NormalizeSafe(new Quaternion(values[o1], values[o1 + 1], values[o1 + 2], values[o1 + 3]));
        if (Quaternion.Dot(q0, q1) < 0f)
        {
            q1 = -q1;
        }

        return AnimationPose.NormalizeSafe(Quaternion.Slerp(q0, q1, u));
    }

    private static float SampleScalar(AnimationInterpolation mode, float[] values, int stride, int component, int i0, int i1, float u, float dt)
    {
        if (mode == AnimationInterpolation.Step || i0 == i1)
        {
            int o = (mode == AnimationInterpolation.CubicSpline ? (i0 * 3 + 1) : i0) * stride + component;
            return values[o];
        }

        if (mode == AnimationInterpolation.CubicSpline)
        {
            float v0 = values[(i0 * 3 + 1) * stride + component];
            float b0 = values[(i0 * 3 + 2) * stride + component];
            float a1 = values[(i1 * 3 + 0) * stride + component];
            float v1 = values[(i1 * 3 + 1) * stride + component];

            float u2 = u * u;
            float u3 = u2 * u;
            float h00 = (2f * u3) - (3f * u2) + 1f;
            float h10 = u3 - (2f * u2) + u;
            float h01 = (-2f * u3) + (3f * u2);
            float h11 = u3 - u2;
            return (h00 * v0) + (h10 * dt * b0) + (h01 * v1) + (h11 * dt * a1);
        }

        float s0 = values[i0 * stride + component];
        float s1 = values[i1 * stride + component];
        return s0 + ((s1 - s0) * u);
    }
}
