using System.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Physics;

/// <summary>
/// What the physics library cannot know by itself and a host gives it, so that the library needs no content: the models and physics materials that a <see cref="Collider"/> names by handle. A game session
/// gives one (<see cref="PhysicsWorld.Assets"/>); a world without one still has box, sphere, capsule and cylinder colliders, which need none.
/// </summary>
public interface IPhysicsAssets
{
    /// <summary>
    /// The collision shape a model was imported with, in the model's own space. The host keeps it: the caller does not destroy it, and the same model gives the same shape each time.
    /// </summary>
    /// <param name="model">The model's handle (the <c>ModelRenderer.Model</c> number).</param>
    /// <exception cref="ValueException">The model has no collision shape or cannot be read; the message says what to do and is logged with the entity.</exception>
    PhysicsShape ModelShape(uint model);

    /// <summary>The physics material a <see cref="Collider.Material"/> handle names, or null when it names none that can be read.</summary>
    PhysicsMaterial? Material(uint handle);

    /// <summary>The handle of the model drawn on <paramref name="entity"/> (its <c>ModelRenderer</c>), or 0 when it has none.</summary>
    uint ModelOf(Entity entity);

    /// <summary>The box of a model in its own space, for a collider that is fitted to it; false when the model is unknown or cannot be read.</summary>
    bool TryGetBounds(uint model, out Vector3 min, out Vector3 max);

    /// <summary>
    /// The ragdoll a model was imported with (its <c>&lt;Ragdoll/&gt;</c> setting), or null when it has none, is not skinned or cannot be read. The host keeps it: the same model gives the same template each time.
    /// </summary>
    /// <param name="model">The model's handle (the <c>ModelRenderer.Model</c> number).</param>
    RagdollTemplate? RagdollOf(uint model) => null;
}
