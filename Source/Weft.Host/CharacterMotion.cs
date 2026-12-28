using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Navigation;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering.Animation;

namespace Weft.Host;

/// <summary>
/// Gives the movement of the clips of an entity with a <c>RootMotion</c> to what moves the entity: its character controller, whose steps do it, or its navigation agent, which goes along the mesh. Both keep it on the ground, so the ups and
/// downs of the clips stay in the pose. What the physics moves (a dynamic body, a limp ragdoll) is not moved by its clips.
/// </summary>
internal sealed class CharacterMotion(World world, PhysicsWorld physics, NavigationSystem navigation) : IRootMotionMover
{
    private const RootMotionParts OnTheGround = RootMotionParts.Travel | RootMotionParts.Turn;

    private readonly HashSet<ulong> _refused = [];

    public RootMotionParts PartsOf(Entity entity)
    {
        if (physics.TryGetCharacter(entity, out CharacterController? character))
        {
            return character.UseGravity ? OnTheGround : RootMotionParts.All;
        }

        if (physics.IsRagdollSimulated(entity))
        {
            return RootMotionParts.None;
        }

        if (physics.TryGetMotion(entity, out MotionKind motion) && motion == MotionKind.Dynamic)
        {
            if (_refused.Add(entity.Id))
            {
                Log.Warn("Animation", $"the RootMotion of {world.GetName(entity) ?? entity.ToString()} does not move it: it has a dynamic rigid body, which the physics moves. Give it a character controller, or make the body kinematic.");
            }

            return RootMotionParts.None;
        }

        return navigation.IsOnMesh(entity) ? OnTheGround : RootMotionParts.All;
    }

    public Double3 PlaceOf(Entity entity, Double3 position) => physics.TryGetCharacter(entity, out CharacterController? character) ? character.PositionAhead : position;

    public bool Move(Entity entity, Vector3 travel, Quaternion turn, float deltaSeconds)
    {
        if (physics.TryGetCharacter(entity, out CharacterController? character))
        {
            character.MoveBy(travel, deltaSeconds);
            if (!turn.IsIdentity)
            {
                character.SetRotation(Quaternion.Normalize(character.Rotation * turn));
            }

            return true;
        }

        return navigation.IsOnMesh(entity) && navigation.MoveAgent(entity, travel);
    }
}
