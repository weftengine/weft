using System;
using System.Numerics;

namespace Weft.Rendering.Animation;

/// <summary>Blends two <see cref="AnimationPose"/> instances.</summary>
public static class PoseBlender
{
    /// <summary>
    /// Blends <paramref name="a"/> toward <paramref name="b"/> by <paramref name="weight"/> in <c>[0, 1]</c> and writes into <paramref name="output"/>.
    /// <paramref name="output"/> may alias <paramref name="a"/> or <paramref name="b"/>.
    /// </summary>
    public static void Blend(AnimationPose a, AnimationPose b, float weight, AnimationPose output)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(output);

        float w = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        int jointCount = Math.Min(output.JointCount, Math.Min(a.JointCount, b.JointCount));
        for (int i = 0; i < jointCount; i++)
        {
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

        int morphCount = Math.Min(output.MorphWeightCount, Math.Min(a.MorphWeightCount, b.MorphWeightCount));
        for (int i = 0; i < morphCount; i++)
        {
            float ma = a.MorphWeights[i];
            float mb = b.MorphWeights[i];
            output.MorphWeights[i] = ma + ((mb - ma) * w);
        }
    }
}
