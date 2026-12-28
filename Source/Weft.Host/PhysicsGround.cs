using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering.Animation;

namespace Weft.Host;

/// <summary>
/// The ground for the feet of characters (<c>FootIk</c>), which is what the physics has under them. The bodies of the character itself and of what it carries are no ground, nor is anything while its character controller is in the air or
/// its gravity is off, or its ragdoll is limp.
/// </summary>
internal sealed class PhysicsGround(World world, PhysicsWorld physics) : IFootGround
{
    private const int MostHits = 8;

    private readonly List<PhysicsHit> _hits = [];

    public bool IsOnGround(Entity entity) => physics.TryGetCharacter(entity, out CharacterController? character) ? character.UseGravity && character.IsOnGround : !physics.IsRagdollSimulated(entity);

    public bool TryFind(Entity entity, Double3 from, Vector3 down, float distance, uint layers, out FootGround ground)
    {
        _ = physics.RaycastAll(from, down, distance, _hits, new QueryOptions(Mask: layers, Limit: MostHits));
        foreach (PhysicsHit hit in _hits)
        {
            // What it starts in is a wall beside the character, and no ground.
            if (hit.Distance > 0f && !IsPartOf(hit.Entity, entity))
            {
                ground = new FootGround(hit.Entity, hit.Point, hit.Normal);
                return true;
            }
        }

        ground = default;
        return false;
    }

    private bool IsPartOf(Entity part, Entity whole)
    {
        for (Entity at = part; !at.IsNull; at = world.GetParent(at))
        {
            if (at == whole)
            {
                return true;
            }
        }

        return false;
    }
}
