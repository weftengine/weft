using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>
/// What the editor does with a <see cref="Collider"/> and its model's bounds: the model it is fitted to, the numbers that fit it (<see cref="Fitted"/>), and the edit that writes them (<see cref="Fit"/>, one step to undo),
/// so that a size that was left to the model (0) becomes numbers a person can tune. It also lists the colliders that make up a body, as the physics world gathers them.
/// </summary>
public static class ColliderFit
{
    /// <summary>The model a collider is fitted to and takes its shape from: the one it names, else the one the entity draws; 0 for none.</summary>
    public static uint ModelOf(World world, Entity entity, in Collider collider)
    {
        ArgumentNullException.ThrowIfNull(world);
        return collider.Model != 0 ? collider.Model : world.TryGet(entity, out ModelRenderer renderer) ? renderer.Model : 0;
    }

    /// <summary>
    /// <paramref name="collider"/> with its size taken from the box <paramref name="min"/> to <paramref name="max"/> (a model's bounds): a box has that size, a sphere half of the longest side as its radius, a capsule and a
    /// cylinder half of the longer of width and depth as the radius and the height as the height, all centered on the box (the center replaces the one it had). The rotation stays. A model collider has nothing to fit and is
    /// returned as it is. A side of nothing (a flat model) gets <see cref="ColliderGeometry.MinimumSize"/>, so that it is not 0 again, which means "fit".
    /// </summary>
    public static Collider Fitted(in Collider collider, Vector3 min, Vector3 max)
    {
        Collider fitted = collider;
        Vector3 size = Vector3.Max(max - min, new Vector3(ColliderGeometry.MinimumSize));
        switch (collider.Shape)
        {
            case ColliderShape.Box:
                fitted.Size = size;
                break;
            case ColliderShape.Sphere:
                fitted.Radius = Math.Max(size.X, Math.Max(size.Y, size.Z)) / 2;
                break;
            case ColliderShape.Capsule:
            case ColliderShape.Cylinder:
                fitted.Radius = Math.Max(size.X, size.Z) / 2;
                fitted.Height = size.Y;
                break;
            default:
                return collider;
        }

        fitted.Center = (min + max) / 2;
        return fitted;
    }

    /// <summary>The bounds of the model a collider on <paramref name="entity"/> would be fitted to; false when it has no model or the model does not load.</summary>
    public static bool TryGetBounds(EditorProject project, Entity entity, out Vector3 min, out Vector3 max)
    {
        ArgumentNullException.ThrowIfNull(project);
        min = max = default;
        World world = project.World;
        if (entity.Id == 0 || !world.IsAlive(entity))
        {
            return false;
        }

        uint model = world.TryGet(entity, out Collider collider) ? ModelOf(world, entity, in collider) : world.TryGet(entity, out ModelRenderer renderer) ? renderer.Model : 0;
        if (model == 0 || project.Session.Models.BoundsOf(model) is not { } bounds)
        {
            return false;
        }

        (min, max) = bounds;
        return true;
    }

    /// <summary>Whether <see cref="Fit"/> would change a collider of <paramref name="entity"/>: it has a box, sphere, capsule or cylinder collider and a model with bounds.</summary>
    public static bool CanFit(EditorProject project, Entity entity) =>
        project.World.TryGet(entity, out Collider collider) && collider.Shape != ColliderShape.Model && TryGetBounds(project, entity, out _, out _);

    /// <summary>
    /// Fits the collider of each of <paramref name="targets"/> that can be fitted to its model's bounds (<see cref="Fitted"/>) as one step on the history (undone in one go). Returns how many were changed; 0 when none could
    /// be or they already were.
    /// </summary>
    public static int Fit(EditorProject project, IReadOnlyList<Entity> targets)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(targets);
        World world = project.World;
        Entity id = world.Component<Collider>();
        var commands = new List<IEditCommand>();
        foreach (Entity target in targets)
        {
            if (!world.TryGet(target, out Collider collider) || !TryGetBounds(project, target, out Vector3 min, out Vector3 max))
            {
                continue;
            }

            Collider fitted = Fitted(in collider, min, max);
            ReadOnlySpan<byte> after = MemoryMarshal.AsBytes(new ReadOnlySpan<Collider>(in fitted));
            if (after.SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<Collider>(in collider))) || FieldEditCommands.SetBytes(project.WorldRef, [target], id, 0, after, "Fit collider to model bounds") is not { } command)
            {
                continue;
            }

            commands.Add(command);
        }

        if (commands.Count == 0)
        {
            return 0;
        }

        project.History.Execute(commands.Count == 1 ? commands[0] : new CompositeCommand("Fit colliders to model bounds", commands));
        project.History.Seal();
        return commands.Count;
    }

    /// <summary>
    /// The colliders that make up the body of <paramref name="body"/>, as the physics world gathers them: its own, and those of its children (and theirs) that have no rigidbody of their own. Empty for an entity that is no
    /// rigidbody.
    /// </summary>
    public static List<Entity> CollidersOf(World world, Entity body)
    {
        ArgumentNullException.ThrowIfNull(world);
        var found = new List<Entity>();
        Collect(world, body, found);
        return found;
    }

    private static void Collect(World world, Entity node, List<Entity> into)
    {
        if (world.Has<Collider>(node))
        {
            into.Add(node);
        }

        foreach (Entity child in world.Children(node).Where(c => !world.Has<Rigidbody>(c)))
        {
            Collect(world, child, into);
        }
    }
}
