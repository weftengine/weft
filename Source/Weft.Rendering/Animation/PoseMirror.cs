using System.Numerics;
using System.Runtime.CompilerServices;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>
/// Changes the left and the right of poses of one skeleton: what the left hand did the right one does. A joint takes the movement of its pair (<see cref="JointPairs"/>) away from the rest pose, mirrored at the plane between the left and
/// the right of the model (X = 0), so that joints whose axes are not mirrored themselves, which is what most tools make, come out right. The rest pose is taken to be the same on both sides.
/// </summary>
internal sealed class PoseMirror
{
    private static readonly ConditionalWeakTable<SkinData, PoseMirror> s_known = [];

    private readonly SkeletonAsset? _skeleton;
    private readonly int[] _pairs;
    private readonly Quaternion[] _before;
    private readonly Quaternion[] _after;
    private readonly Quaternion[] _frames;
    private readonly Vector3[] _rest;

    private PoseMirror(SkinData skin, SkeletonAsset? skeleton)
    {
        _skeleton = skeleton;
        _pairs = JointPairs.Of(skin, skeleton?.HumanoidOf(skin));
        int count = _pairs.Length;
        _before = new Quaternion[count];
        _after = new Quaternion[count];
        _frames = new Quaternion[count];
        _rest = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            _frames[i] = JointPlace.Of(skin.ParentWorld(i, skin.RestMatrices)).Rotation;
            _rest[i] = skin.Joints[i].RestTranslation;
        }

        // A joint at rest is turned B in the model and what it hangs from F. The pair's turn away from rest, mirrored, put on this joint's own rest, is F^-1 m(F' q B'^-1) B, and mirroring goes through a product.
        for (int i = 0; i < count; i++)
        {
            int pair = _pairs[i];
            _before[i] = Quaternion.Conjugate(_frames[i]) * Mirrored(_frames[pair]);
            _after[i] = Quaternion.Conjugate(Mirrored(RestOf(skin, pair))) * RestOf(skin, i);
        }
    }

    private Quaternion RestOf(SkinData skin, int joint) => _frames[joint] * AnimationPose.NormalizeSafe(skin.Joints[joint].RestRotation);

    /// <summary>The mirror of <paramref name="skin"/>, whose model has the skeleton <paramref name="skeleton"/>, or none: made once, and again when the skeleton is another one.</summary>
    public static PoseMirror For(SkinData skin, SkeletonAsset? skeleton = null)
    {
        if (!s_known.TryGetValue(skin, out PoseMirror? mirror) || !ReferenceEquals(mirror._skeleton, skeleton))
        {
            mirror = new PoseMirror(skin, skeleton);
            s_known.AddOrUpdate(skin, mirror);
        }

        return mirror;
    }

    /// <summary>Writes <paramref name="pose"/> with its sides changed into <paramref name="output"/>, which is another.</summary>
    /// <param name="pose">The pose.</param>
    /// <param name="output">Where it goes.</param>
    /// <param name="root">The joint whose <see cref="AnimationPose.RootTravel"/> it is.</param>
    public void Apply(AnimationPose pose, AnimationPose output, int root)
    {
        output.CopyFrom(pose);
        for (int i = 0; i < _pairs.Length && i < pose.JointCount; i++)
        {
            int pair = _pairs[i];
            output.Rotations[i] = AnimationPose.NormalizeSafe(_before[i] * Mirrored(pose.Rotations[pair]) * _after[i]);
            output.Translations[i] = _rest[i] + Mirrored(pose.Translations[pair] - _rest[pair], i, pair);
            output.Scales[i] = pose.Scales[pair];
        }

        if ((uint)root < (uint)_pairs.Length)
        {
            output.RootTravel = Mirrored(pose.RootTravel, root, root);
        }
    }

    private Vector3 Mirrored(Vector3 movement, int joint, int pair)
    {
        movement = Vector3.Transform(movement, _frames[pair]);
        movement.X = -movement.X;
        return Vector3.Transform(movement, Quaternion.Conjugate(_frames[joint]));
    }

    private static Quaternion Mirrored(Quaternion turn) => new(turn.X, -turn.Y, -turn.Z, turn.W);
}
