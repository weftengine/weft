using System;
using System.Numerics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>
/// Puts a layer over a pose in the ways that are more than a blend of the two (<see cref="PoseBlender"/>): added to it, as what the layer does away from another pose, and with the turns taken in the character and not in the joints, so that
/// what the layer has point somewhere does so whatever the joints under it do. Made for one skeleton; nothing is allocated when it is used.
/// </summary>
internal sealed class LayerBlender
{
    private readonly SkinData _skin;
    private readonly int[] _order; // each joint after the one it hangs from
    private readonly Quaternion[] _between; // the turn of what is between a joint and its parent and is no joint
    private readonly Quaternion[] _under;
    private readonly Quaternion[] _layer;
    private readonly Quaternion[] _from;
    private readonly Quaternion[] _made;

    public LayerBlender(SkinData skin)
    {
        _skin = skin;
        int count = skin.Joints.Length;
        _order = new int[count];
        _between = new Quaternion[count];
        _under = new Quaternion[count];
        _layer = new Quaternion[count];
        _from = new Quaternion[count];
        _made = new Quaternion[count];
        var depth = new int[count];
        for (int i = 0; i < count; i++)
        {
            _order[i] = i;
            _between[i] = JointPlace.Of(skin.Joints[i].ParentTransform).Rotation;
            for (int up = skin.Joints[i].ParentIndex; (uint)up < (uint)count && depth[i] < count; up = skin.Joints[up].ParentIndex)
            {
                depth[i]++;
            }
        }

        Array.Sort(depth, _order);
    }

    /// <summary>Whether it was made for <paramref name="skin"/>.</summary>
    public bool IsFor(SkinData skin) => ReferenceEquals(_skin, skin);

    /// <summary>
    /// Adds to <paramref name="pose"/> what <paramref name="layer"/> does away from <paramref name="from"/>, as much as <paramref name="weight"/> and <paramref name="mask"/> say. The movement of the root is added too, with joint
    /// <paramref name="root"/>.
    /// </summary>
    public void Add(AnimationPose pose, AnimationPose layer, AnimationPose from, float weight, float[]? mask, int root, bool inCharacter)
    {
        if (inCharacter)
        {
            TurnsOf(pose, _under);
            TurnsOf(layer, _layer);
            TurnsOf(from, _from);
        }

        foreach (int i in _order)
        {
            float w = mask is null ? weight : weight * mask[i];
            if (w <= 0f)
            {
                Keep(pose, i, inCharacter);
                continue;
            }

            pose.Translations[i] += w * (layer.Translations[i] - from.Translations[i]);
            pose.Scales[i] *= Vector3.Lerp(Vector3.One, Ratio(layer.Scales[i], from.Scales[i]), w);
            if (inCharacter)
            {
                Turn(pose, i, Share(_layer[i] * Quaternion.Conjugate(_from[i]), w) * _under[i]);
            }
            else
            {
                Quaternion away = AnimationPose.NormalizeSafe(layer.Rotations[i]) * Quaternion.Conjugate(AnimationPose.NormalizeSafe(from.Rotations[i]));
                pose.Rotations[i] = AnimationPose.NormalizeSafe(Share(away, w) * AnimationPose.NormalizeSafe(pose.Rotations[i]));
            }
        }

        float moves = mask is null ? weight : (uint)root < (uint)mask.Length ? weight * mask[root] : 0f;
        pose.RootTravel += layer.RootTravel * moves;
        pose.RootTurn += layer.RootTurn * moves;
        pose.Releases = PoseBlender.Released(pose, layer, weight);
        for (int i = 0; i < pose.MorphWeightCount && i < layer.MorphWeightCount && i < from.MorphWeightCount && mask is null; i++)
        {
            pose.MorphWeights[i] += weight * (layer.MorphWeights[i] - from.MorphWeights[i]);
        }
    }

    /// <summary>Blends <paramref name="pose"/> toward <paramref name="layer"/> as <see cref="PoseBlender"/> does, but for the turns, which are those that the joints have in the character.</summary>
    public void BlendInCharacter(AnimationPose pose, AnimationPose layer, float weight, float[]? mask, int root)
    {
        TurnsOf(pose, _under);
        TurnsOf(layer, _layer);
        PoseBlender.Blend(pose, layer, weight, pose, mask, root); // the rest, and turns that are replaced below
        foreach (int i in _order)
        {
            float w = mask is null ? weight : weight * mask[i];
            if (w <= 0f)
            {
                Keep(pose, i, inCharacter: true);
                continue;
            }

            Turn(pose, i, Between(_under[i], _layer[i], w));
        }
    }

    // How each joint is turned in the character.
    private void TurnsOf(AnimationPose pose, Quaternion[] turns)
    {
        foreach (int i in _order)
        {
            turns[i] = AnimationPose.NormalizeSafe(Above(i, turns) * AnimationPose.NormalizeSafe(pose.Rotations[i]));
        }
    }

    private Quaternion Above(int joint, Quaternion[] turns) =>
        _skin.Joints[joint].ParentIndex is var parent && (uint)parent < (uint)turns.Length ? turns[parent] * _between[joint] : _between[joint];

    // A joint that the layer leaves alone goes along with what it hangs from.
    private void Keep(AnimationPose pose, int joint, bool inCharacter)
    {
        if (inCharacter)
        {
            _made[joint] = AnimationPose.NormalizeSafe(Above(joint, _made) * AnimationPose.NormalizeSafe(pose.Rotations[joint]));
        }
    }

    // Has a joint turned so in the character, from what it hangs from as that is now.
    private void Turn(AnimationPose pose, int joint, Quaternion turn)
    {
        _made[joint] = AnimationPose.NormalizeSafe(turn);
        pose.Rotations[joint] = AnimationPose.NormalizeSafe(Quaternion.Conjugate(Above(joint, _made)) * _made[joint]);
    }

    private static Quaternion Share(Quaternion turn, float weight) => Between(Quaternion.Identity, turn, weight);

    private static Quaternion Between(Quaternion a, Quaternion b, float weight) => weight >= 1f ? b : Quaternion.Slerp(a, Quaternion.Dot(a, b) < 0f ? -b : b, weight);

    private static Vector3 Ratio(Vector3 a, Vector3 b)
    {
        static float One(float a, float b) => MathF.Abs(b) > 1e-6f ? a / b : 1f;
        return new Vector3(One(a.X, b.X), One(a.Y, b.Y), One(a.Z, b.Z));
    }
}
