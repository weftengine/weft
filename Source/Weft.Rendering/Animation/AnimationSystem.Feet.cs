using System;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

public sealed partial class AnimationSystem
{
    // How long the feet and the hips take for 63 % of the way to another height, in seconds: a step is a tenth of a second or two.
    private const float FootSeconds = 0.05f;
    private const float HipsSeconds = 0.09f;

    private readonly Query<FootIk> _feetQuery;
    private readonly EachAction<FootIk> _findFeet;

    /// <summary>Where the ground is, for the characters with a <see cref="FootIk"/>. Null leaves their feet to the animation.</summary>
    public IFootGround? FootGround { get; set; }

    // A place on something that may move: a lift, a ship.
    private readonly record struct Anchor(Entity On, Double3 Place, Quaternion Turn);

    private struct Foot
    {
        public int Upper;
        public int Lower;
        public int Ankle;
        public float Height; // of the ankle over the sole
        public float Length; // from the ankle to the ball of the foot
        public Vector3 Front; // of the character, as the foot has it

        public float Offset; // how much higher the ground is here than where the character stands, in the model's space
        public Vector3 Normal;
        public Vector3 Shift; // in the world: from where the animation has the foot to where it is held
        public float Twist;
        public bool IsHeld;
        public Anchor Held;
        public Anchor Before; // where the animation had it in the last frame
        public Entity On;
    }

    private sealed class FeetOf
    {
        public uint LastTick;
        public FootIk Settings;

        public SkinData? Skin;
        public HumanoidMap? Body;
        public int Hips = -1;
        public float Leg;
        public Foot[] Feet = [];

        public bool HasBegun;
        public float HipsOffset;
        public float Weight;
        public Anchor Stood; // where the character was in the last frame
    }

    private void FindFeet(Entity entity, ref FootIk feet)
    {
        if (FootGround is null)
        {
            return;
        }

        if (!_states.TryGetValue(entity.Id, out EntityAnimState? state) || state.LastTick != _tick)
        {
            _ = EnsureAnimated(entity); // one that plays nothing stands on the ground too: from the next update on
            return;
        }

        state.Feet ??= new FeetOf();
        (state.Feet.LastTick, state.Feet.Settings) = (_tick, feet);
    }

    private void PlantFeet(EntityAnimState state, float deltaSeconds)
    {
        if (state.Feet is not { } feet)
        {
            return;
        }

        if (feet.LastTick != _tick || FootGround is not { } ground)
        {
            state.Feet = null;
            return;
        }

        SkinData skin = state.Skin;
        AnimationPose pose = state.CurrentPose;
        Trs at = _world.ComputeWorldTransform(state.Entity);
        float scale = MathF.Abs(at.Scale.Y);
        FindLegs(feet, state.Entity, skin);
        if (feet.Feet.Length == 0 || !(scale > 1e-6f) || !float.IsFinite((float)(at.Position.X + at.Position.Y + at.Position.Z)))
        {
            return;
        }

        float release = float.IsFinite(feet.Settings.Release) ? Math.Clamp(feet.Settings.Release, 0f, 1f) : 0f;
        bool stands = release < 1f && ground.IsOnGround(state.Entity);
        if (!stands && feet.Weight < 1e-3f)
        {
            (feet.HasBegun, feet.Weight) = (false, 0f); // in the air: nothing is asked of the physics
            return;
        }

        Vector3 up = Vector3.Transform(Vector3.UnitY, at.Rotation);
        float leg = feet.Leg * scale;
        Climb(feet, at, up, scale, leg);
        feet.Weight = feet.HasBegun ? Ease(feet.Weight, stands ? 1f : 0f, deltaSeconds, HipsSeconds) : 1f;

        Matrix4x4[] joints = state.WorldScratch;
        pose.ComputeWorldMatrices(skin, joints);
        float reach = feet.Settings.Reach > 0f && float.IsFinite(feet.Settings.Reach) ? feet.Settings.Reach : leg * 0.5f;
        float steepest = LimitOf(feet.Settings.SlopeDegrees, FootIk.DefaultSlopeDegrees, 89f);
        float lowest = float.MaxValue;
        Span<Vector3> targets = stackalloc Vector3[feet.Feet.Length];
        Span<Quaternion> turns = stackalloc Quaternion[feet.Feet.Length];
        for (int i = 0; i < feet.Feet.Length; i++)
        {
            ref Foot foot = ref feet.Feet[i];
            (Vector3 ankle, Quaternion turned) = PlaceIn(joints[foot.Ankle]);
            float lift = (ankle.Y - foot.Height) / feet.Leg;
            Hold(ref foot, at, at.TransformPoint(ankle), up, leg, lift, stands && !feet.Settings.FreeFeet, feet.HasBegun, deltaSeconds);

            Vector3 sole = at.InverseTransformPoint(at.TransformPoint(ankle) + (Double3)foot.Shift);
            var twist = Quaternion.CreateFromAxisAngle(Vector3.UnitY, foot.Twist);
            Vector3 front = Vector3.Transform(Vector3.Transform(foot.Front, turned), twist);
            front = new Vector3(front.X, 0f, front.Z) is var flat && flat.LengthSquared() > 1e-6f ? Vector3.Normalize(flat) : Vector3.UnitZ;
            (float offset, Vector3 normal) = GroundUnder(ground, state.Entity, feet.Settings.Layers, at, up, sole, front * foot.Length, reach, scale, steepest, out foot.On);
            foot.Before = AnchorOn(foot.On, at.TransformPoint(ankle), at.Rotation);
            if (foot.IsHeld && foot.Held.On != foot.On)
            {
                Trs held = PlaceNow(foot.Held);
                foot.Held = AnchorOn(foot.On, held.Position, held.Rotation); // it stands on something else now, which may move
            }

            foot.Offset = feet.HasBegun ? Ease(foot.Offset, offset, deltaSeconds, FootSeconds) : offset;
            foot.Normal = Vector3.Normalize(feet.HasBegun ? Vector3.Lerp(foot.Normal, normal, StepOf(deltaSeconds, FootSeconds)) : normal);

            // A foot in the air is turned as the animation has it, and one on the ground as the ground is: the ankle is then over the sole, and not straight above it.
            float flatness = Math.Clamp((0.25f - lift) / 0.2f, 0f, 1f);
            Vector3 tilted = (foot.Normal - Vector3.UnitY) * (foot.Height * flatness);
            targets[i] = new Vector3(sole.X, ankle.Y + foot.Offset, sole.Z) + tilted;
            lowest = Math.Min(lowest, Math.Min(offset, MostHips(joints, foot, new Vector3(sole.X, ankle.Y + offset, sole.Z) + tilted, high: reach / scale)));
            turns[i] = Quaternion.Slerp(Quaternion.Identity, IkSolver.FromToRotation(Vector3.UnitY, foot.Normal), flatness) * twist * turned;
        }

        // The hips go down with the lower foot, and as far as both legs need to reach. The other leg bends.
        feet.HipsOffset = feet.HasBegun ? Ease(feet.HipsOffset, lowest, deltaSeconds, HipsSeconds) : lowest;
        Stand(feet, at);
        feet.HasBegun = true;
        float weight = feet.Weight * (1f - release);
        if (weight < 1e-3f)
        {
            return;
        }

        if (Matrix4x4.Invert(skin.ParentWorld(feet.Hips, joints), out Matrix4x4 intoParent))
        {
            pose.Translations[feet.Hips] += Vector3.TransformNormal(new Vector3(0f, feet.HipsOffset * weight, 0f), intoParent);
        }

        for (int i = 0; i < feet.Feet.Length; i++)
        {
            ref Foot foot = ref feet.Feet[i];
            (Vector3 ankle, Quaternion turned) = PlaceIn(joints[foot.Ankle]);
            var lowered = new Vector3(0f, feet.HipsOffset * weight, 0f);
            Vector3 to = Vector3.Lerp(ankle, targets[i], weight);

            // The knee points as in the animation, and a straight leg bends to the front.
            Vector3 front = Vector3.Transform(foot.Front, turned);
            Vector3 knee = BendOf(joints[foot.Upper].Translation + lowered, joints[foot.Lower].Translation + lowered, ankle + lowered, to) + (new Vector3(front.X, 0f, front.Z) * (feet.Leg * 0.05f));
            _ = IkSolver.SolveTwoBone(pose, skin, foot.Upper, foot.Lower, foot.Ankle, to, knee);
            IkSolver.Turn(pose, skin, foot.Ankle, AnimationPose.NormalizeSafe(Quaternion.Slerp(turned, Quaternion.Dot(turned, turns[i]) < 0f ? -turns[i] : turns[i], weight)), 1f);
        }
    }

    // How far up the hips can go, or how far down they must, for a leg to reach a place.
    private static float MostHips(Matrix4x4[] joints, in Foot foot, Vector3 to, float high)
    {
        Vector3 hip = joints[foot.Upper].Translation, knee = joints[foot.Lower].Translation, ankle = joints[foot.Ankle].Translation;
        float leg = Vector3.Distance(hip, knee) + Vector3.Distance(knee, ankle);
        float aside = new Vector2(to.X - hip.X, to.Z - hip.Z).LengthSquared();
        return Math.Max(to.Y + MathF.Sqrt(Math.Max((leg * leg) - aside, 0f)) - hip.Y, -high);
    }

    // A character that goes up a step does it in one frame. Its body follows from where it was; a slope, a lift and a place far away are no steps.
    private void Climb(FeetOf feet, in Trs at, Vector3 up, float scale, float leg)
    {
        if (!feet.HasBegun)
        {
            return;
        }

        var moved = (Vector3)(at.Position - PlaceNow(feet.Stood).Position);
        float rise = Vector3.Dot(moved, up);
        float along = (moved - (up * rise)).Length();
        if (!(moved.LengthSquared() < leg * leg))
        {
            feet.HasBegun = false;
            for (int i = 0; i < feet.Feet.Length; i++)
            {
                (feet.Feet[i].IsHeld, feet.Feet[i].Shift, feet.Feet[i].Twist) = (false, default, 0f);
            }

            return;
        }

        if (MathF.Abs(rise) > (along * 1.5f) + (leg * 0.02f))
        {
            feet.HipsOffset -= rise / scale;
            for (int i = 0; i < feet.Feet.Length; i++)
            {
                feet.Feet[i].Offset -= rise / scale;
            }
        }
    }

    private void Stand(FeetOf feet, in Trs at)
    {
        Entity on = default;
        for (int i = 0; i < feet.Feet.Length && on.IsNull; i++)
        {
            on = feet.Feet[i].On;
        }

        feet.Stood = AnchorOn(on, at.Position, at.Rotation);
    }

    // Keeps a foot where it is while the animation has it stand: it stays there when the character turns, or is moved a little faster or slower than it walks, until it is lifted or too far away.
    private void Hold(ref Foot foot, in Trs at, Double3 animated, Vector3 up, float leg, float lift, bool mayHold, bool hasBegun, float deltaSeconds)
    {
        if (hasBegun && deltaSeconds > 0f)
        {
            if (foot.IsHeld)
            {
                Trs held = PlaceNow(foot.Held);
                Vector3 off = Flat((Vector3)(held.Position - animated), up);
                float twist = YawBetween(at.Rotation, held.Rotation);
                foot.IsHeld = mayHold && lift < 0.09f && off.Length() < leg * 0.25f && MathF.Abs(twist) < 40f * Degree;
                if (foot.IsHeld)
                {
                    (foot.Shift, foot.Twist) = (off, twist);
                }
            }
            else
            {
                float left = 1f - StepOf(deltaSeconds, FootSeconds);
                (foot.Shift, foot.Twist) = (Flat(foot.Shift, up) * left, foot.Twist * left);
                float speed = Flat((Vector3)(animated - PlaceNow(foot.Before).Position), up).Length() / deltaSeconds;
                if (mayHold && lift < 0.06f && speed < leg * 0.4f && foot.Shift.Length() < leg * 0.05f && MathF.Abs(foot.Twist) < 8f * Degree)
                {
                    foot.IsHeld = true;
                    foot.Held = AnchorOn(foot.On, animated + (Double3)foot.Shift, AnimationPose.NormalizeSafe(at.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitY, foot.Twist)));
                }
            }
        }
    }

    // The height of the ground under a foot and which way it faces, in the space of the model: asked for under the ankle and under the ball.
    private static (float Offset, Vector3 Normal) GroundUnder(IFootGround ground, Entity entity, uint layers, in Trs at, Vector3 up, Vector3 ankle, Vector3 toBall, float reach, float scale, float steepest, out Entity on)
    {
        float high = reach / scale;
        bool heel = ground.TryFind(entity, at.TransformPoint(new Vector3(ankle.X, high, ankle.Z)), -up, reach * 2f, layers, out FootGround under);
        bool ball = ground.TryFind(entity, at.TransformPoint(new Vector3(ankle.X + toBall.X, high, ankle.Z + toBall.Z)), -up, reach * 2f, layers, out FootGround front);
        on = heel ? under.On : ball ? front.On : default;
        if (!heel && !ball)
        {
            return (0f, Vector3.UnitY);
        }

        Quaternion intoModel = Quaternion.Conjugate(at.Rotation);
        float a = heel ? at.InverseTransformPoint(under.Point).Y : 0f, b = ball ? at.InverseTransformPoint(front.Point).Y : 0f;
        Vector3 normal = Vector3.Transform(heel && ball ? under.Normal + front.Normal : heel ? under.Normal : front.Normal, intoModel);
        float offset = heel ? a : b;
        if (heel && ball)
        {
            if (MathF.Abs(b - a) <= toBall.Length() * MathF.Tan(steepest))
            {
                // Both ends of the foot on the ground: it lies along the line between them, and to its sides as the ground does.
                var along = new Vector3(toBall.X, b - a, toBall.Z);
                Vector3 side = Vector3.Cross(normal, along);
                normal = side.LengthSquared() > 1e-10f ? Vector3.Cross(along, side) : normal;
            }
            else
            {
                (offset, normal) = (Math.Max(a, b), Vector3.Transform(a > b ? under.Normal : front.Normal, intoModel)); // on the edge of a step: all of it on the higher side
                on = a > b ? under.On : front.On;
            }
        }

        normal = normal.LengthSquared() > 1e-10f && float.IsFinite(normal.LengthSquared()) ? Vector3.Normalize(normal) : Vector3.UnitY;
        normal = normal.Y < 0f ? Vector3.UnitY : normal;
        float tilt = MathF.Acos(Math.Clamp(normal.Y, -1f, 1f));
        if (tilt > steepest)
        {
            normal = Vector3.Transform(Vector3.UnitY, Quaternion.Slerp(Quaternion.Identity, IkSolver.FromToRotation(Vector3.UnitY, normal), steepest / tilt));
        }

        return (float.IsFinite(offset) ? Math.Clamp(offset, -high, high) : 0f, normal);
    }

    private static float StepOf(float deltaSeconds, float seconds) => deltaSeconds > 0f ? 1f - MathF.Exp(-deltaSeconds / seconds) : 0f;

    private static float Ease(float from, float to, float deltaSeconds, float seconds) => from + ((to - from) * StepOf(deltaSeconds, seconds));

    private static Vector3 Flat(Vector3 v, Vector3 up) => v - (up * Vector3.Dot(v, up));

    // How far one is turned from the other about the up of the first.
    private static float YawBetween(Quaternion from, Quaternion to)
    {
        Quaternion turn = Quaternion.Conjugate(from) * to;
        return MathF.IEEERemainder(2f * MathF.Atan2(turn.Y, turn.W), MathF.Tau);
    }

    private Anchor AnchorOn(Entity on, Double3 place, Quaternion turn)
    {
        if (on.IsNull || !_world.IsAlive(on))
        {
            return new Anchor(default, place, turn);
        }

        Trs ground = _world.ComputeWorldTransform(on) with { Scale = Vector3.One };
        Trs local = new Trs(place, turn, Vector3.One).InLocalOf(ground);
        return new Anchor(on, local.Position, local.Rotation);
    }

    private Trs PlaceNow(in Anchor anchor)
    {
        var place = new Trs(anchor.Place, anchor.Turn, Vector3.One);
        return anchor.On.IsNull || !_world.IsAlive(anchor.On) ? place : place.InWorldOf(_world.ComputeWorldTransform(anchor.On) with { Scale = Vector3.One });
    }

    private void FindLegs(FeetOf feet, Entity entity, SkinData skin)
    {
        HumanoidMap body = _world.TryGet(entity, out ModelRenderer renderer) ? _models.HumanoidOf(renderer.Model) : HumanoidMap.None;
        if (ReferenceEquals(feet.Skin, skin) && ReferenceEquals(feet.Body, body))
        {
            return;
        }

        (feet.Skin, feet.Body, feet.Hips, feet.Feet, feet.HasBegun) = (skin, body, body[HumanoidRole.Hips], [], false);
        (int Upper, int Lower, int Ankle, int Toes)[] legs =
        [
            (body[HumanoidRole.LeftUpperLeg], body[HumanoidRole.LeftLowerLeg], body[HumanoidRole.LeftFoot], body[HumanoidRole.LeftToes]),
            (body[HumanoidRole.RightUpperLeg], body[HumanoidRole.RightLowerLeg], body[HumanoidRole.RightFoot], body[HumanoidRole.RightToes]),
        ];
        bool isPerson = feet.Hips >= 0;
        foreach ((int upper, int lower, int ankle, _) in legs)
        {
            isPerson = isPerson && upper >= 0 && lower >= 0 && ankle >= 0 && IkSolver.IsChain(skin, upper, lower, ankle);
        }

        if (!isPerson)
        {
            Log.Warn("Animation", $"the FootIk of {_world.GetName(entity) ?? entity.ToString()} does nothing: {_models.PathOf(renderer.Model) ?? "its model"} has no hips and legs of a person (what its joints are is in its skeleton)");
            return;
        }

        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        feet.Leg = Vector3.Distance(rest[legs[0].Upper].Translation, rest[legs[0].Lower].Translation) + Vector3.Distance(rest[legs[0].Lower].Translation, rest[legs[0].Ankle].Translation);
        if (!(feet.Leg > 1e-5f))
        {
            return;
        }

        var found = new Foot[legs.Length];
        for (int i = 0; i < legs.Length; i++)
        {
            (Vector3 ankle, Quaternion turned) = PlaceIn(rest[legs[i].Ankle]);
            float length = legs[i].Toes >= 0 ? Flat(rest[legs[i].Toes].Translation - ankle, Vector3.UnitY).Length() : 0f;
            found[i] = new Foot
            {
                Upper = legs[i].Upper,
                Lower = legs[i].Lower,
                Ankle = legs[i].Ankle,
                Height = Math.Clamp(ankle.Y, 0f, feet.Leg * 0.3f),
                Length = length > feet.Leg * 0.05f ? length : feet.Leg * 0.15f,
                Front = Vector3.Transform(Vector3.UnitZ, Quaternion.Conjugate(turned)),
                Normal = Vector3.UnitY,
            };
        }

        feet.Feet = found;
    }
}
