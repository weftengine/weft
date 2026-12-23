using System;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Host;

/// <summary>
/// What a session's physics world knows about the game's assets (<see cref="IPhysicsAssets"/>): the models the colliders name (their collision shape, as <c>assets:load_physics_shape</c> makes it, and their bounds
/// for a collider that is fitted to the model) and the <c>.wphy</c> materials.
/// </summary>
internal sealed class SessionPhysicsAssets(World world, ModelLibrary models, AssetLibrary assets) : IPhysicsAssets
{
    public PhysicsShape ModelShape(uint model)
    {
        string path = models.PathOf(model) ?? throw new ValueException($"the model {model} has no file, so it has no collision shape (a model made in code has none)");
        return assets.LoadPhysicsShape(path);
    }

    public PhysicsMaterial? Material(uint handle)
    {
        if (assets.PhysicsMaterialPath(handle) is not { } path)
        {
            return null;
        }

        try
        {
            return assets.LoadPhysicsMaterial(path);
        }
        catch (ValueException exception)
        {
            Log.Warn("Physics", $"the physics material {path} is not used: {exception.Message}");
            return null;
        }
    }

    public RagdollTemplate? RagdollOf(uint model)
    {
        if (models.PathOf(model) is not { } path || models.AnimationDataOf(model) is not { } animation || animation.Skins.Count == 0)
        {
            return null;
        }

        return assets.LoadRagdollTemplate(path, animation.Skins[0]);
    }

    public uint ModelOf(Entity entity) => world.TryGet(entity, out ModelRenderer renderer) ? renderer.Model : 0;

    public bool TryGetBounds(uint model, out Vector3 min, out Vector3 max)
    {
        if (models.BoundsOf(model) is { } bounds)
        {
            (min, max) = bounds;
            return true;
        }

        min = max = default;
        return false;
    }
}
