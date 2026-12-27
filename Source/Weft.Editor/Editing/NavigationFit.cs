using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Navigation;
using Weft.Physics;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>
/// Fits a <see cref="NavMeshVolume"/> to the ground it is to be baked from: the box that holds every static collider of the scene (a <see cref="Collider"/> that is on no rigidbody, or on a static one, and is not a trigger:
/// what a bake walks on), measured from the same outlines the viewport draws. The volume's size and its entity's position are written as one step to undo.
/// </summary>
public static class NavigationFit
{
    /// <summary>Whether the bake of a volume counts <paramref name="collider"/> as ground: it is solid, and it has no rigidbody above it (the entity's own included) that moves.</summary>
    public static bool IsStatic(World world, Entity collider)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!world.TryGet(collider, out Collider value) || value.IsTrigger)
        {
            return false;
        }

        for (Entity up = collider; !up.IsNull; up = world.GetParent(up))
        {
            if (world.TryGet(up, out Rigidbody body))
            {
                return body.Motion == RigidbodyMotion.Static;
            }
        }

        return true;
    }

    /// <summary>The box (in the world) of the outlines of every static collider of <paramref name="world"/>; false when there is none (or none that can be drawn: a model collider whose model is not imported).</summary>
    public static bool TryGetGroundBounds(World world, IColliderGizmoSource source, out Double3 min, out Double3 max)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(source);
        var outlines = new DebugDraw();
        foreach (Entity entity in world.UserEntities())
        {
            if (IsStatic(world, entity))
            {
                _ = ColliderGizmos.Draw(outlines, world, source, entity, bright: true);
            }
        }

        min = new Double3(double.MaxValue, double.MaxValue, double.MaxValue);
        max = new Double3(double.MinValue, double.MinValue, double.MinValue);
        foreach (DebugLine line in outlines.Lines)
        {
            Grow(line.From, ref min, ref max);
            Grow(line.To, ref min, ref max);
        }

        return outlines.LineCount > 0;
    }

    private static void Grow(Double3 point, ref Double3 min, ref Double3 max)
    {
        min = new Double3(Math.Min(min.X, point.X), Math.Min(min.Y, point.Y), Math.Min(min.Z, point.Z));
        max = new Double3(Math.Max(max.X, point.X), Math.Max(max.Y, point.Y), Math.Max(max.Z, point.Z));
    }

    /// <summary>
    /// Why <see cref="Fit"/> would do nothing now, or null: the game runs, a prefab is open (the volume selected is the prefab's, and the ground is the scene's), or the scene has no static collider that can be outlined.
    /// It stops at the first one: the inspector asks each frame.
    /// </summary>
    public static string? WhyNot(EditorProject project)
    {
        if (WhyNotNow(project) is { } now)
        {
            return now;
        }

        World world = project.SceneWorld;
        var source = new ProjectColliderSource(project);
        var outline = new DebugDraw();
        foreach (Entity entity in world.UserEntities())
        {
            if (IsStatic(world, entity) && ColliderGizmos.Draw(outline, world, source, entity, bright: true) && outline.LineCount > 0)
            {
                return null;
            }
        }

        return NoGround;
    }

    private const string NoGround = "Needs a static collider in the scene: the ground the volume is baked from.";

    private static string? WhyNotNow(EditorProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.IsPlaying ? "Stop the game to fit the volume."
            : project.InPrefabMode ? "Close the prefab to fit: a volume is fitted to the ground of the scene."
            : null;
    }

    /// <summary>
    /// Sets the size of each of <paramref name="targets"/> that has a <see cref="NavMeshVolume"/> to the box of the ground (<see cref="TryGetGroundBounds"/>) and moves its entity so that the box is centred on it, as one step on
    /// the history, with the agent's height added above the highest ground. A volume ignores its entity's rotation and scale, so only its position changes. Returns how many were fitted; 0 when the scene has no ground or the volumes already fit.
    /// </summary>
    public static int Fit(EditorProject project, IReadOnlyList<Entity> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (WhyNotNow(project) is not null)
        {
            return 0;
        }

        World world = project.SceneWorld;
        if (!TryGetGroundBounds(world, new ProjectColliderSource(project), out Double3 min, out Double3 max))
        {
            return 0;
        }

        Entity volumeId = world.Component<NavMeshVolume>();
        Entity transformId = world.Component<Transform>();
        int sizeOffset = FieldOffset(nameof(NavMeshVolume.Size));
        var commands = new List<IEditCommand>();
        foreach (Entity target in targets)
        {
            if (!world.IsAlive(target) || !world.Has<NavMeshVolume>(target))
            {
                continue;
            }

            var parts = new List<IEditCommand>();

            // The box of the ground with the agent's height above its highest point, so that there is room over a level that has no ceiling.
            Double3 top = new(max.X, max.Y + world.Get<NavMeshVolume>(target).Resolve().AgentHeight, max.Z);
            Double3 centre = (min + top) * 0.5;
            Vector3 fitted = Vector3.Max(new Vector3((float)(top.X - min.X), (float)(top.Y - min.Y), (float)(top.Z - min.Z)), new Vector3(0.01f));
            if (FieldEditCommands.SetBytes(project.WorldRef, [target], volumeId, sizeOffset, MemoryMarshal.AsBytes(new ReadOnlySpan<Vector3>(in fitted)), "Fit navigation volume") is { } resize)
            {
                parts.Add(resize);
            }

            // The position in the parent's space that puts the entity at the centre (the volume ignores the entity's own turn and scale).
            Trs now = world.ComputeWorldTransform(target);
            Trs there = new(centre, now.Rotation, now.Scale);
            Entity parent = world.GetParent(target);
            Transform own = world.TryGet(target, out Transform transform) ? transform : Transform.Identity;
            Trs local = parent.IsNull ? there : there.InLocalOf(world.ComputeWorldTransform(parent), own.ToTrs());
            own.Position = local.Position;
            if (FieldEditCommands.SetBytes(project.WorldRef, [target], transformId, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<Transform>(in own)), "Fit navigation volume") is { } move)
            {
                parts.Add(move);
            }

            if (parts.Count > 0)
            {
                commands.Add(parts.Count == 1 ? parts[0] : new CompositeCommand("Fit navigation volume", parts));
            }
        }

        if (commands.Count == 0)
        {
            return 0;
        }

        project.History.Execute(commands.Count == 1 ? commands[0] : new CompositeCommand("Fit navigation volumes", commands));
        project.History.Seal();
        return commands.Count;
    }

    private static int FieldOffset(string name)
    {
        foreach (FieldDef field in TypeRegistry.GetComponent<NavMeshVolume>().Fields)
        {
            if (field.Name == name)
            {
                return field.Offset;
            }
        }

        throw new InvalidOperationException($"NavMeshVolume has no field {name}.");
    }
}
