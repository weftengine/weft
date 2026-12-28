using System;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace Weft.Rendering.Animation;

/// <summary>Blends two <see cref="AnimationPose"/> instances.</summary>
public static class PoseBlender
{
    /// <summary>
    /// Blends <paramref name="a"/> toward <paramref name="b"/> by <paramref name="weight"/> in <c>[0, 1]</c> and writes into <paramref name="output"/>.
    /// <paramref name="output"/> may alias <paramref name="a"/> or <paramref name="b"/>.
    /// </summary>
    public static void Blend(AnimationPose a, AnimationPose b, float weight, AnimationPose output) => Blend(a, b, weight, output, null, 0);

    /// <summary>
    /// The same as much as <paramref name="mask"/> has of each joint (all of each without one): at 0 a joint is that of <paramref name="a"/>. The root's movement goes with joint <paramref name="root"/>, and the morph weights are those of
    /// <paramref name="a"/> when there is a mask.
    /// </summary>
    internal static void Blend(AnimationPose a, AnimationPose b, float weight, AnimationPose output, float[]? mask, int root)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(output);

        float all = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        int jointCount = Math.Min(output.JointCount, Math.Min(a.JointCount, b.JointCount));
        for (int i = 0; i < jointCount; i++)
        {
            float w = mask is null ? all : all * mask[i];
            if (w <= 0f && mask is not null)
            {
                output.Translations[i] = a.Translations[i];
                output.Rotations[i] = a.Rotations[i];
                output.Scales[i] = a.Scales[i];
                continue;
            }

            output.Translations[i] = Vector3.Lerp(a.Translations[i], b.Translations[i], w);
            output.Scales[i] = Vector3.Lerp(a.Scales[i], b.Scales[i], w);

            Quaternion qa = AnimationPose.NormalizeSafe(a.Rotations[i]);
            Quaternion qb = AnimationPose.NormalizeSafe(b.Rotations[i]);
            if (Quaternion.Dot(qa, qb) < 0f)
            {
                qb = -qb;
            }

            output.Rotations[i] = AnimationPose.NormalizeSafe(Quaternion.Slerp(qa, qb, w));
        }

        float moves = mask is null ? all : (uint)root < (uint)mask.Length ? all * mask[root] : 0f;
        output.RootTravel = Vector3.Lerp(a.RootTravel, b.RootTravel, moves);
        output.RootTurn = a.RootTurn + ((b.RootTurn - a.RootTurn) * moves);
        output.Releases = mask is null ? a.Releases + ((b.Releases - a.Releases) * all) : Released(a, b, all);
        int morphCount = Math.Min(output.MorphWeightCount, Math.Min(a.MorphWeightCount, b.MorphWeightCount));
        for (int i = 0; i < morphCount; i++)
        {
            float ma = a.MorphWeights[i];
            float mb = b.MorphWeights[i];
            output.MorphWeights[i] = mask is null ? ma + ((mb - ma) * all) : ma;
        }
    }

    /// <summary>The goals that are let go with a layer over a pose: what the pose lets go stays so, and the layer lets go of its own. A hand leaves the rifle for a layer that reloads, and one that aims does not put the feet of a jump on the ground.</summary>
    internal static Vector256<float> Released(AnimationPose pose, AnimationPose layer, float weight) => Vector256.Max(pose.Releases, layer.Releases * weight);
}
