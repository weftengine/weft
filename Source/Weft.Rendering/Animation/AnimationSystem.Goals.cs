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
    private const int MostBones = 64;

    private readonly Query<IkGoal> _goalQuery;
    private readonly EachAction<IkGoal> _findGoal;
    private readonly List<GoalOf> _goals = [];
    private readonly Dictionary<ulong, GoalLimb> _limbs = []; // of the goals, by their entity
    private readonly List<ulong> _staleLimbs = [];

    private readonly record struct GoalOf(ulong Character, int Depth, Entity Entity, IkGoal Goal);

    // What a goal says, looked up in the skeleton of its character: the joints from the first that turns to the one that reaches.
    private sealed class GoalLimb
    {
        public uint LastTick;
        public SkinData? Skin;
        public IReadOnlyList<ImportSocket>? Sockets;
        public uint Joint;
        public int Bones;
        public int[] Chain = [];
        public JointPoint Point;
    }

    // Finds the goals of this frame and whose they are. They are solved from the character down, so that what a hand holds is in place before another hand reaches for it.
    private void CollectGoals()
    {
        _goals.Clear();
        _goalQuery.Each(_findGoal);
        if (_goals.Count == 0 && _limbs.Count == 0)
        {
            return;
        }

        _goals.Sort(static (a, b) => a.Character != b.Character ? a.Character.CompareTo(b.Character) : a.Depth != b.Depth ? a.Depth.CompareTo(b.Depth) : a.Entity.Id.CompareTo(b.Entity.Id));
        for (int i = 0; i < _goals.Count;)
        {
            int first = i;
            ulong character = _goals[i].Character;
            while (i < _goals.Count && _goals[i].Character == character)
            {
                i++;
            }

            if (_states.TryGetValue(character, out EntityAnimState? state) && state.LastTick == _tick)
            {
                (state.FirstGoal, state.Goals) = (first, i - first);
            }
            else
            {
                _ = EnsureAnimated(new Entity(character)); // one that plays nothing can still reach: from the next update on
            }
        }

        _staleLimbs.Clear();
        foreach (KeyValuePair<ulong, GoalLimb> limb in _limbs)
        {
            if (limb.Value.LastTick != _tick && !_world.IsAlive(new Entity(limb.Key)))
            {
                _staleLimbs.Add(limb.Key);
            }
        }

        foreach (ulong entity in _staleLimbs)
        {
            _ = _limbs.Remove(entity);
        }
    }

    private void FindGoal(Entity entity, ref IkGoal goal)
    {
        if (goal.Joint == 0 || goal.Release >= 1f)
        {
            return;
        }

        // The first above it whose skeleton has the joint: a rifle between the two may be a model too.
        int depth = 1;
        for (Entity above = _world.GetParent(entity); !above.IsNull; above = _world.GetParent(above), depth++)
        {
            if (_world.TryGet(above, out ModelRenderer renderer) && renderer.Model != 0 && !_models.IsReadingAnimationOf(renderer.Model) && _models.AnimationDataOf(renderer.Model) is { Skins: [{ Joints.Length: > 0 } skin, ..] }
                && LimbOf(entity, goal, above, renderer.Model, skin).Chain.Length > 0)
            {
                _goals.Add(new GoalOf(above.Id, depth, entity, goal));
                return;
            }
        }
    }

    private GoalLimb LimbOf(Entity entity, in IkGoal goal, Entity character, uint model, SkinData skin)
    {
        if (!_limbs.TryGetValue(entity.Id, out GoalLimb? limb))
        {
            _limbs[entity.Id] = limb = new GoalLimb();
        }

        limb.LastTick = _tick;
        IReadOnlyList<ImportSocket> sockets = _models.SocketsOf(model);
        if (ReferenceEquals(limb.Skin, skin) && ReferenceEquals(limb.Sockets, sockets) && limb.Joint == goal.Joint && limb.Bones == goal.Bones)
        {
            return limb;
        }

        (limb.Skin, limb.Sockets, limb.Joint, limb.Bones) = (skin, sockets, goal.Joint, goal.Bones);
        string name = _models.Joints.NameOf(goal.Joint) ?? "";
        limb.Chain = TryFindPoint(skin, sockets, name, out limb.Point) && limb.Point.Joint >= 0 ? ChainOf(skin, _models.HumanoidOf(model), limb.Point.Joint, goal.Bones) : [];
        if (limb.Chain.Length == 0)
        {
            Log.Warn("Animation", $"{_world.GetName(entity) ?? entity.ToString()} is a goal for '{name}', and {_models.PathOf(model) ?? "the model"} of {_world.GetName(character) ?? character.ToString()} has no such joint below others");
        }

        return limb;
    }

    // The joints that turn, and the one that reaches. An arm and a leg are known by what the joints are of a body: a rig may have more of them, that only twist, in between.
    private static int[] ChainOf(SkinData skin, HumanoidMap body, int tip, int bones)
    {
        if (bones <= 0)
        {
            (HumanoidRole Root, HumanoidRole Mid)? limb = body.RoleOf(tip) switch
            {
                HumanoidRole.LeftHand => (HumanoidRole.LeftUpperArm, HumanoidRole.LeftLowerArm),
                HumanoidRole.RightHand => (HumanoidRole.RightUpperArm, HumanoidRole.RightLowerArm),
                HumanoidRole.LeftFoot => (HumanoidRole.LeftUpperLeg, HumanoidRole.LeftLowerLeg),
                HumanoidRole.RightFoot => (HumanoidRole.RightUpperLeg, HumanoidRole.RightLowerLeg),
                _ => null,
            };
            if (limb is { } known && IkSolver.IsChain(skin, body[known.Root], body[known.Mid], tip))
            {
                return [body[known.Root], body[known.Mid], tip];
            }
        }

        var chain = new List<int> { tip };
        for (int up = skin.Joints[tip].ParentIndex; (uint)up < (uint)skin.Joints.Length && chain.Count <= (bones <= 0 ? 2 : Math.Min(bones, MostBones)); up = skin.Joints[up].ParentIndex)
        {
            chain.Add(up);
        }

        chain.Reverse();
        return chain.Count > 1 ? [.. chain] : [];
    }

    private void ReachGoals(EntityAnimState state)
    {
        SkinData skin = state.Skin;
        AnimationPose pose = state.CurrentPose;
        int last = state.FirstGoal + state.Goals;
        for (int i = state.FirstGoal; i < last; i++)
        {
            GoalOf reach = _goals[i];
            GoalLimb limb = _limbs[reach.Entity.Id];
            if (!ReferenceEquals(limb.Skin, skin) || !_world.IsAlive(reach.Entity))
            {
                continue;
            }

            IkGoal goal = reach.Goal;
            pose.ComputeWorldMatrices(skin, state.WorldScratch); // for what hangs from a joint: the goals before this one have moved some
            Trs place = PlaceFor(state.Entity, !goal.Target.IsNull && _world.IsAlive(goal.Target) ? goal.Target : reach.Entity);
            var at = (Vector3)place.Position;
            float weight = Held(goal.Release) * Held(state, _models.Joints.NameOf(goal.Joint));
            if (weight <= 0f)
            {
                continue;
            }

            Vector3? pole = !goal.Pole.IsNull && _world.IsAlive(goal.Pole) ? (Vector3)PlaceFor(state.Entity, goal.Pole).Position : null;
            int tip = limb.Chain[^1];
            Quaternion turned = AnimationPose.NormalizeSafe(place.Rotation * Quaternion.Conjugate(limb.Point.Rotation));

            // A socket is beside its joint, and goes round it as the limb turns the joint: the second time is near enough.
            bool isBeside = limb.Point.Position != Vector3.Zero;
            for (int round = 0; round < (isBeside && !goal.TurnJoint ? 3 : 1); round++)
            {
                if (round > 0)
                {
                    pose.ComputeWorldMatrices(skin, state.WorldScratch, tip);
                }

                Quaternion rotation = goal.TurnJoint ? turned : JointPlace.Of(state.WorldScratch[tip]).Rotation;
                Reach(pose, skin, limb.Chain, state.WorldScratch, at - Vector3.Transform(limb.Point.Position, rotation), pole, isBeside && !goal.TurnJoint ? 1f : weight, pose);
            }

            if (goal.TurnJoint)
            {
                IkSolver.Turn(pose, skin, tip, turned, weight);
            }
        }

        state.Goals = 0;
    }

    // How much of a goal is left by what lets go of it: its component, and the graph for as long as a pose shows.
    private static float Held(float release) => 1f - Math.Clamp(float.IsFinite(release) ? release : 0f, 0f, 1f);

    private static float Held(EntityAnimState state, string? goal)
    {
        if (goal is not null && state.GraphInstance is { Goals.IsEmpty: false } graph && graph.Goals.IndexOf(goal) is >= 0 and var at)
        {
            return Held(state.CurrentPose.Releases[at]);
        }

        return 1f;
    }

    private static void Reach(AnimationPose pose, SkinData skin, int[] chain, ReadOnlySpan<Matrix4x4> joints, Vector3 to, Vector3? pole, float weight, AnimationPose into)
    {
        if (chain.Length != 3)
        {
            _ = IkSolver.SolveChain(into, skin, chain, to, weight, pole);
            return;
        }

        _ = IkSolver.SolveTwoBone(pose, skin, chain[0], chain[1], chain[2], to, pole ?? BendOf(joints[chain[0]].Translation, joints[chain[1]].Translation, joints[chain[2]].Translation, to), weight);
    }

    // Where the elbow points in the animation, turned with the arm: to a point that is beside the new line of the arm as the elbow is beside the old one.
    private static Vector3 BendOf(Vector3 root, Vector3 mid, Vector3 tip, Vector3 to)
    {
        Vector3 along = tip - root;
        Vector3 off = along.LengthSquared() > 1e-10f ? mid - root - (along * (Vector3.Dot(mid - root, along) / along.LengthSquared())) : mid - root;
        return root + Vector3.Transform(off, IkSolver.FromToRotation(along, to - root));
    }

    // Where an entity is in the space of a character, as it is in this frame: what hangs from a joint of the character is where the pose that is being made has that joint, which its transform does not say yet.
    private Trs PlaceFor(Entity character, Entity entity)
    {
        Trs place = Trs.Identity;
        for (Entity at = entity; !at.IsNull; at = _world.GetParent(at))
        {
            if (at == character)
            {
                return place;
            }

            if (_world.TryGet(at, out Transform local))
            {
                place = place.InWorldOf(local.Rotation == default ? Trs.Identity : local.ToTrs());
            }

            if (_world.TryGet(at, out Attachment attachment) && _attachments.TryPlace(at, _world.GetParent(at), attachment.Joint, out Trs held))
            {
                place = place.InWorldOf(held);
            }
        }

        return _world.ComputeWorldTransform(entity).InLocalOf(_world.ComputeWorldTransform(character));
    }
}
