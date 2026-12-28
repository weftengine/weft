using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

public sealed partial class AnimationSystem
{
    private const float Degree = MathF.PI / 180f;

    private readonly Query<LookAt> _lookQuery;
    private readonly EachAction<LookAt> _findLook;

    // What a character looks at, with the joints that turn for it, and where it has got to: the direction in angles from the front of its body, and how much of it there is over the animation.
    private sealed class LookOf
    {
        public uint LastTick;
        public LookAt Settings;

        public SkinData? Skin;
        public IReadOnlyList<ImportSocket>? Sockets;
        public HumanoidMap? Body;
        public uint Joint;
        public int Bones;
        public int[] Chain = []; // the joint that looks is the last
        public JointPoint Point;
        public Vector3 Front; // of the body, as the joint that looks has it

        public float Yaw;
        public float Pitch;
        public float Weight;
    }

    private void FindLook(Entity entity, ref LookAt look)
    {
        if (!_states.TryGetValue(entity.Id, out EntityAnimState? state) || state.LastTick != _tick)
        {
            if (!look.Target.IsNull)
            {
                _ = EnsureAnimated(entity); // one that plays nothing can still look: from the next update on
            }

            return;
        }

        if (state.Look is null && look.Target.IsNull)
        {
            return;
        }

        state.Look ??= new LookOf();
        (state.Look.LastTick, state.Look.Settings) = (_tick, look);
    }

    private void Look(EntityAnimState state, float deltaSeconds)
    {
        if (state.Look is not { } look)
        {
            return;
        }

        if (look.LastTick != _tick)
        {
            state.Look = null;
            return;
        }

        if (!_world.TryGet(state.Entity, out ModelRenderer renderer))
        {
            return;
        }

        SkinData skin = state.Skin;
        AnimationPose pose = state.CurrentPose;
        FindJoints(look, state.Entity, renderer.Model, skin);
        if (look.Chain.Length == 0)
        {
            return;
        }

        Matrix4x4[] joints = state.WorldScratch;
        pose.ComputeWorldMatrices(skin, joints);

        // The front of the body is what the first joint that turns hangs from: a character that leans or lies has its sides and its up there.
        int under = skin.Joints[look.Chain[0]].ParentIndex;
        Quaternion body = (uint)under < (uint)joints.Length ? AnimationPose.NormalizeSafe(JointPlace.Of(joints[under]).Rotation * Quaternion.Conjugate(JointPlace.Of(skin.RestMatrices[under]).Rotation)) : Quaternion.Identity;
        Quaternion inBody = Quaternion.Conjugate(body);
        int last = look.Chain[^1];
        (Vector3 head, Quaternion turned) = PlaceIn(joints[last]);
        (float yaw, float pitch) = AnglesOf(Vector3.Transform(Vector3.Transform(look.Front, turned), inBody));

        Vector3? target = TargetOf(state.Entity, look.Settings.Target);
        Vector3 eye = head + Vector3.Transform(look.Point.Position, turned);
        (float Yaw, float Pitch) seen = target is { } point ? AnglesOf(Vector3.Transform(point - eye, inBody)) : default;
        Follow(look, target is null ? null : seen, deltaSeconds);
        float weight = look.Weight * (1f - Math.Clamp(float.IsFinite(look.Settings.Release) ? look.Settings.Release : 0f, 0f, 1f));
        if (weight < 1e-4f)
        {
            return;
        }

        // From the direction that the animation has to the wanted one by the angles, so that the head keeps its tilt. The joints share the turn: one after the other, about the same axis.
        Quaternion from = Quaternion.Conjugate(TurnOf(yaw, pitch));
        (float Yaw, float Pitch) to = (yaw + (MathF.IEEERemainder(look.Yaw - yaw, MathF.Tau) * weight), pitch + ((look.Pitch - pitch) * weight));
        Quaternion turn = body * TurnOf(to.Yaw, to.Pitch) * from * inBody;
        if (look.Chain.Length > 1)
        {
            Quaternion share = Quaternion.Slerp(Quaternion.Identity, turn.W < 0f ? -turn : turn, 1f / look.Chain.Length);
            for (int i = 0; i < look.Chain.Length - 1; i++)
            {
                int joint = look.Chain[i];
                Quaternion parent = JointPlace.Of(skin.ParentWorld(joint, joints)).Rotation;
                pose.Rotations[joint] = AnimationPose.NormalizeSafe(Quaternion.Conjugate(parent) * share * JointPlace.Of(joints[joint]).Rotation);
            }

            pose.ComputeWorldMatrices(skin, joints);
            head = PlaceIn(joints[last]).Position;
        }

        // The joint that looks has the rest. It is no longer where it was, so what is near is in another direction: a barrel beside its joint takes a few looks.
        (float Yaw, float Pitch) aside = default;
        for (int round = 0; target is { } at && round < 12; round++)
        {
            Vector3 now = head + Vector3.Transform(look.Point.Position, turn * turned);
            (float Yaw, float Pitch) there = AnglesOf(Vector3.Transform(at - now, inBody));
            (float Yaw, float Pitch) next = (MathF.IEEERemainder(there.Yaw - seen.Yaw, MathF.Tau) * weight, (there.Pitch - seen.Pitch) * weight);
            turn = body * TurnOf(to.Yaw + next.Yaw, to.Pitch + next.Pitch) * from * inBody;
            if (MathF.Abs(next.Yaw - aside.Yaw) + MathF.Abs(next.Pitch - aside.Pitch) < 1e-4f)
            {
                break;
            }

            aside = next;
        }

        pose.Rotations[last] = AnimationPose.NormalizeSafe(Quaternion.Conjugate(JointPlace.Of(skin.ParentWorld(last, joints)).Rotation) * turn * turned);
    }

    // Goes on towards the target, or away from it when there is none or it is behind the back.
    private static void Follow(LookOf look, (float Yaw, float Pitch)? seen, float deltaSeconds)
    {
        float side = LimitOf(look.Settings.SideDegrees, LookAt.DefaultSideDegrees, 180f);
        float up = LimitOf(look.Settings.UpDegrees, LookAt.DefaultUpDegrees, 89f);
        float seconds = look.Settings.Seconds > 0f && float.IsFinite(look.Settings.Seconds) ? look.Settings.Seconds : LookAt.DefaultSeconds;
        float step = deltaSeconds > 0f ? 1f - MathF.Exp(-3f * deltaSeconds / seconds) : 0f; // 95 % of the way in that time
        float weight = 0f;
        if (seen is { } at && float.IsFinite(at.Yaw + at.Pitch))
        {
            // A little past what it can see it still tries. Then less and less, so that it does not turn from one side to the other when the target passes behind it.
            float past = side + (20f * Degree);
            float end = Math.Min(side + (60f * Degree), MathF.PI);
            weight = side >= MathF.PI - 1e-3f || MathF.Abs(at.Yaw) <= past ? 1f : Math.Clamp((end - MathF.Abs(at.Yaw)) / Math.Max(end - past, 1e-3f), 0f, 1f);
            float yaw = Math.Clamp(at.Yaw, -side, side);
            float pitch = Math.Clamp(at.Pitch, -up, up);
            bool begins = look.Weight < 1e-3f;
            float way = yaw - look.Yaw;
            look.Yaw = begins ? yaw : look.Yaw + ((side >= MathF.PI - 1e-3f ? MathF.IEEERemainder(way, MathF.Tau) : way) * step); // one that turns all the way round takes the short one
            look.Pitch = begins ? pitch : look.Pitch + ((pitch - look.Pitch) * step);
        }

        look.Weight += (weight - look.Weight) * step;
    }

    private static float LimitOf(float degrees, float usual, float most) => Math.Clamp(degrees > 0f ? degrees : usual, 0f, most) * Degree;

    // The turn to the side about +Y and up, of a direction whose front is +Z.
    private static (float Yaw, float Pitch) AnglesOf(Vector3 direction) => (MathF.Atan2(direction.X, direction.Z), MathF.Atan2(direction.Y, MathF.Sqrt((direction.X * direction.X) + (direction.Z * direction.Z))));

    private static Quaternion TurnOf(float yaw, float pitch) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -pitch);

    private static (Vector3 Position, Quaternion Rotation) PlaceIn(in Matrix4x4 joint)
    {
        JointPlace place = JointPlace.Of(joint);
        return (place.Position, place.Rotation);
    }

    // Where the target is in the space of the character: the head of a person, and else the entity.
    private Vector3? TargetOf(Entity character, Entity target)
    {
        if (target.IsNull || target == character || !_world.IsAlive(target))
        {
            return null;
        }

        Trs place = PlaceFor(character, target);
        if (_world.TryGet(target, out ModelRenderer renderer) && renderer.Model != 0 && _models.HumanoidOf(renderer.Model) is { IsHumanoid: true } person && person[HumanoidRole.Head] is >= 0 and var head
            && _models.AnimationDataOf(renderer.Model) is { Skins: [{ } skin, ..] })
        {
            ReadOnlySpan<Matrix4x4> pose = PoseOf(target, skin);
            return (Vector3)place.TransformPoint((pose.IsEmpty ? skin.RestMatrices : pose)[head].Translation);
        }

        return (Vector3)place.Position;
    }

    private void FindJoints(LookOf look, Entity entity, uint model, SkinData skin)
    {
        IReadOnlyList<ImportSocket> sockets = _models.SocketsOf(model);
        HumanoidMap body = _models.HumanoidOf(model);
        LookAt settings = look.Settings;
        if (ReferenceEquals(look.Skin, skin) && ReferenceEquals(look.Sockets, sockets) && ReferenceEquals(look.Body, body) && look.Joint == settings.Joint && look.Bones == settings.Bones)
        {
            return;
        }

        (look.Skin, look.Sockets, look.Body, look.Joint, look.Bones, look.Chain) = (skin, sockets, body, settings.Joint, settings.Bones, []);
        string name = settings.Joint == 0 ? "" : _models.Joints.NameOf(settings.Joint) ?? "";
        look.Point = new JointPoint(body[HumanoidRole.Head], Vector3.Zero, Quaternion.Identity);
        if ((settings.Joint != 0 && !TryFindPoint(skin, sockets, name, out look.Point)) || look.Point.Joint < 0)
        {
            Log.Warn("Animation", $"{_world.GetName(entity) ?? entity.ToString()} cannot look at anything: {_models.PathOf(model) ?? "its model"} has no {(settings.Joint == 0 ? "joint that is the head of a person: name one" : $"joint '{name}'")}");
            return;
        }

        int joint = look.Point.Joint;
        bool isSocket = false;
        for (int i = 0; i < sockets.Count; i++)
        {
            isSocket |= settings.Joint != 0 && sockets[i].Name == name;
        }

        look.Front = Vector3.Transform(Vector3.UnitZ, isSocket ? look.Point.Rotation : Quaternion.Conjugate(JointPlace.Of(skin.RestMatrices[joint]).Rotation));
        look.Chain = LookChainOf(skin, body, joint, settings.Bones);
    }

    private static int[] LookChainOf(SkinData skin, HumanoidMap body, int joint, int bones)
    {
        var chain = new List<int> { joint };
        if (bones <= 0 && body.RoleOf(joint) == HumanoidRole.Head)
        {
            int chest = body[HumanoidRole.UpperChest] is >= 0 and var upper ? upper : body[HumanoidRole.Chest] is >= 0 and var middle ? middle : body[HumanoidRole.Spine];
            foreach (int below in (ReadOnlySpan<int>)[body[HumanoidRole.Neck], chest])
            {
                if (below >= 0 && below != chain[^1] && skin.IsInSubtree(chain[^1], below))
                {
                    chain.Add(below);
                }
            }
        }

        for (int up = skin.Joints[joint].ParentIndex; (uint)up < (uint)skin.Joints.Length && chain.Count < Math.Min(bones, MostBones); up = skin.Joints[up].ParentIndex)
        {
            chain.Add(up);
        }

        chain.Reverse();
        return [.. chain];
    }
}
