using System;
using System.Numerics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>A movement on the ground: where to, seen from where it starts and the way one faces there, and how far one has turned to the left after it.</summary>
/// <param name="Travel">Where to, in the space of the model.</param>
/// <param name="Turn">The angle about the up axis, in radians.</param>
internal readonly record struct RootStep(Vector3 Travel, float Turn)
{
    /// <summary>This movement and then <paramref name="next"/>.</summary>
    public RootStep Then(RootStep next) => new(Travel + Turned(next.Travel, Turn), Turn + next.Turn);

    /// <summary>The way back.</summary>
    public RootStep Back() => new(-Turned(Travel, -Turn), -Turn);

    public static Vector3 Turned(Vector3 v, float angle) => angle == 0f ? v : Vector3.Transform(v, Quaternion.CreateFromAxisAngle(Vector3.UnitY, angle));

    /// <summary>The same angle between half a turn to the right and half a turn to the left.</summary>
    public static float Wrapped(float angle) => MathF.IEEERemainder(angle, MathF.Tau);
}

/// <summary>
/// Takes the way that clips move a character out of their poses: the joint that carries the body stays where the clip starts, facing as it does there, and what it moved and turned by goes with the pose
/// (<see cref="AnimationPose.RootTravel"/>, <see cref="AnimationPose.RootTurn"/>), to be blended as the pose is.
/// </summary>
internal sealed class RootPath
{
    private const int MostLoops = 64; // in one frame

    private readonly SkinData _skin;
    private readonly Matrix4x4 _toModel; // from what the joint hangs from, at rest
    private readonly Matrix4x4 _fromModel;
    private readonly Quaternion _frame;

    /// <summary>Paths of the joint <paramref name="joint"/> of <paramref name="skin"/>.</summary>
    /// <param name="skin">The joints.</param>
    /// <param name="joint">The one that carries the body.</param>
    /// <param name="parts">What is taken of its movement, unless a clip keeps it in the pose (<see cref="AnimationClipData.RootMotion"/>).</param>
    public RootPath(SkinData skin, int joint, RootMotionParts parts)
    {
        (_skin, Joint, Parts) = (skin, joint, parts);
        _toModel = skin.Joints[joint].ParentTransform;
        int guard = skin.Joints.Length;
        for (int up = skin.Joints[joint].ParentIndex; (uint)up < (uint)skin.Joints.Length && guard-- > 0; up = skin.Joints[up].ParentIndex)
        {
            SkeletonJoint above = skin.Joints[up];
            _toModel *= Matrix4x4.CreateScale(above.RestScale) * Matrix4x4.CreateFromQuaternion(AnimationPose.NormalizeSafe(above.RestRotation)) * Matrix4x4.CreateTranslation(above.RestTranslation) * above.ParentTransform;
        }

        if (!Matrix4x4.Invert(_toModel, out _fromModel))
        {
            _toModel = _fromModel = Matrix4x4.Identity;
        }

        _frame = Matrix4x4.Decompose(_toModel, out _, out Quaternion turn, out _) ? AnimationPose.NormalizeSafe(turn) : Quaternion.Identity;
    }

    public int Joint { get; }

    public RootMotionParts Parts { get; }

    /// <summary>Whether these are the paths that are asked for.</summary>
    public bool IsFor(SkinData skin, int joint, RootMotionParts parts) => ReferenceEquals(_skin, skin) && Joint == joint && Parts == parts;

    /// <summary>
    /// Takes the movement out of <paramref name="pose"/>, which is that of <paramref name="clip"/> at <paramref name="to"/>.
    /// </summary>
    /// <param name="clip">The clip.</param>
    /// <param name="pose">Its pose.</param>
    /// <param name="from">Where the clip was a frame before, in lengths: counted on through the loops when it does.</param>
    /// <param name="to">Where it is.</param>
    /// <param name="loops">Whether it begins again at its end.</param>
    public void Take(AnimationClipData clip, AnimationPose pose, double from, double to, bool loops)
    {
        RootMotionParts parts = Parts & clip.RootMotion;
        if (parts == RootMotionParts.None)
        {
            (pose.RootTravel, pose.RootTurn) = (Vector3.Zero, 0f);
            return;
        }

        bool turns = (parts & RootMotionParts.Turn) != 0;
        double before = loops ? Math.Floor(from) : 0;
        double after = loops ? Math.Floor(to) : 0;
        Quaternion startsTurned = turns ? TurnAt(clip, 0f) : Quaternion.Identity;
        RootStep now = At(clip, (float)((to - after) * clip.Duration), startsTurned, parts);
        RootStep step = At(clip, (float)((from - before) * clip.Duration), startsTurned, parts).Back();
        if (after != before)
        {
            RootStep loop = At(clip, clip.Duration, startsTurned, parts);
            loop = after > before ? loop : loop.Back();
            for (int i = (int)Math.Min(Math.Abs(after - before), MostLoops); i > 0; i--)
            {
                step = step.Then(loop);
            }
        }

        step = step.Then(now);
        pose.RootTravel = step.Travel;
        pose.RootTurn = RootStep.Wrapped(step.Turn);

        // The joint as it is seen from where the character has gone: where the clip starts, when nothing stays in the pose.
        pose.Translations[Joint] = (parts & (RootMotionParts.Travel | RootMotionParts.Height)) == (RootMotionParts.Travel | RootMotionParts.Height)
            ? AnimationSampler.SampleTranslation(clip, _skin, Joint, 0f)
            : Vector3.Transform(RootStep.Turned(Vector3.Transform(pose.Translations[Joint], _toModel) - now.Travel, -now.Turn), _fromModel);
        if (turns)
        {
            pose.Rotations[Joint] = AnimationPose.NormalizeSafe(Quaternion.Conjugate(_frame) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, -now.Turn) * _frame * AnimationPose.NormalizeSafe(pose.Rotations[Joint]));
        }
    }

    /// <summary>How a clip moves a character from one second of it to another, also backwards.</summary>
    public RootStep Between(AnimationClipData clip, float from, float to)
    {
        RootMotionParts parts = Parts & clip.RootMotion;
        if (parts == RootMotionParts.None)
        {
            return default;
        }

        Quaternion startsTurned = (parts & RootMotionParts.Turn) != 0 ? TurnAt(clip, 0f) : Quaternion.Identity;
        RootStep step = At(clip, from, startsTurned, parts).Back().Then(At(clip, to, startsTurned, parts));
        return step with { Turn = RootStep.Wrapped(step.Turn) };
    }

    // How the clip has moved a character from its start to a time: a character that stood at the origin, and is there now, has the joint where the clip has it.
    private RootStep At(AnimationClipData clip, float time, Quaternion startsTurned, RootMotionParts parts)
    {
        Vector3 start = Vector3.Transform(AnimationSampler.SampleTranslation(clip, _skin, Joint, 0f), _toModel);
        Vector3 place = Vector3.Transform(AnimationSampler.SampleTranslation(clip, _skin, Joint, time), _toModel);
        float turn = 0f;
        if ((parts & RootMotionParts.Turn) != 0)
        {
            Quaternion away = TurnAt(clip, time) * Quaternion.Conjugate(startsTurned);
            turn = RootStep.Wrapped(2f * MathF.Atan2(away.Y, away.W));
        }

        Vector3 travel = place - RootStep.Turned(start, turn);
        if ((parts & RootMotionParts.Travel) == 0)
        {
            travel = new Vector3(0f, travel.Y, 0f);
        }

        return new RootStep((parts & RootMotionParts.Height) != 0 ? travel : travel with { Y = 0f }, turn);
    }

    private Quaternion TurnAt(AnimationClipData clip, float time) => _frame * AnimationPose.NormalizeSafe(AnimationSampler.SampleRotation(clip, _skin, Joint, time));
}
