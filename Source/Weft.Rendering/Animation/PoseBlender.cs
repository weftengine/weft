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
    public static void Blend(AnimationPose a, AnimationPose b, float weight, AnimationPose output) => Blend(a, b, weight, output, null, 0);

    /// <summary>The same for the joints <paramref name="mask"/> has set (every joint without one): the others, the morph weights and, unless joint <paramref name="root"/> is set, the root's movement are those of <paramref name="a"/>.</summary>
    internal static void Blend(AnimationPose a, AnimationPose b, float weight, AnimationPose output, bool[]? mask, int root)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(output);

        float w = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        int jointCount = Math.Min(output.JointCount, Math.Min(a.JointCount, b.JointCount));
        for (int i = 0; i < jointCount; i++)
        {
            if (mask is not null && !mask[i])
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

        output.RootTravel = mask is null || ((uint)root < (uint)mask.Length && mask[root]) ? Vector3.Lerp(a.RootTravel, b.RootTravel, w) : a.RootTravel;
        int morphCount = Math.Min(output.MorphWeightCount, Math.Min(a.MorphWeightCount, b.MorphWeightCount));
        for (int i = 0; i < morphCount; i++)
        {
            float ma = a.MorphWeights[i];
            float mb = b.MorphWeights[i];
            output.MorphWeights[i] = mask is null ? ma + ((mb - ma) * w) : ma;
        }
    }
}
