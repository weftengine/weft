using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Navigation;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>Which navigation meshes the viewport draws (and, in All, the boxes of every volume, area and obstacle).</summary>
public enum NavigationGizmoMode
{
    /// <summary>None.</summary>
    Off,

    /// <summary>The meshes of the selected volumes.</summary>
    Selected,

    /// <summary>The meshes of every volume, and the boxes of every navigation component, dimly.</summary>
    All,
}

/// <summary>
/// What the viewport draws of navigation: the boxes of <see cref="NavMeshVolume"/>, <see cref="NavArea"/> and <see cref="NavObstacle"/> and the way of a <see cref="NavLink"/> (a selected one in the selection's colour, like a global-illumination volume's box,
/// and with <see cref="NavigationGizmoMode.All"/> every other one dimly), and the polygons of the baked meshes (<see cref="NavigationSystem.DrawDebug"/>) of the selected volumes or of all.
/// </summary>
public static class NavigationGizmos
{
    /// <summary>The colour of a volume's box when it is not selected and all are shown.</summary>
    public static uint DimVolumeColor { get; } = DebugColor.Rgba(60, 150, 210, 170);

    /// <summary>The colour of an area's box when it is not selected and all are shown.</summary>
    public static uint DimAreaColor { get; } = DebugColor.Rgba(190, 90, 190, 170);

    /// <summary>The colour of an obstacle's shape when it is not selected and all are shown.</summary>
    public static uint DimObstacleColor { get; } = DebugColor.Rgba(210, 130, 40, 170);

    /// <summary>The colour of a link's way when it is not selected and all are shown.</summary>
    public static uint DimLinkColor { get; } = DebugColor.Rgba(70, 170, 110, 170);

    /// <summary>Whether <paramref name="entity"/> has a component that this draws a shape for.</summary>
    public static bool HasShape(World world, Entity entity) => world.Has<NavMeshVolume>(entity) || world.Has<NavArea>(entity) || world.Has<NavObstacle>(entity) || world.Has<NavLink>(entity);

    /// <summary>
    /// Outlines the navigation shapes of <paramref name="entity"/> at <paramref name="placement"/> in <paramref name="color"/>: the box of a volume (its size along the world's axes: the entity's turn and scale do not count),
    /// the box of an area (turned by the entity's yaw, its scale multiplying the size), the box or cylinder of an obstacle and the way of a link (also when
    /// <paramref name="entity"/> is the child that a link leads to, so that it is seen while its end is moved). Returns how many shapes were drawn.
    /// </summary>
    public static int DrawShapes(DebugDraw debug, World world, Entity entity, in Trs placement, uint color) =>
        DrawShapes(debug, world, entity, placement, color, color, color, color);

    private static int DrawShapes(DebugDraw debug, World world, Entity entity, in Trs placement, uint volumeColor, uint areaColor, uint obstacleColor, uint linkColor)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        int drawn = 0;
        if (world.TryGet(entity, out NavMeshVolume volume))
        {
            debug.Box(placement.Position, volume.Resolve().Size * 0.5f, Quaternion.Identity, volumeColor);
            drawn++;
        }

        if (world.TryGet(entity, out NavArea area))
        {
            NavAreaBox box = NavAreaBox.Of(area, placement, default);
            debug.Box(placement.Position, box.HalfExtents, Quaternion.CreateFromAxisAngle(Vector3.UnitY, box.Yaw), areaColor);
            drawn++;
        }

        if (world.TryGet(entity, out NavObstacle obstacle))
        {
            if (obstacle.Shape == NavObstacleShape.Box)
            {
                Vector3 along = Vector3.Transform(Vector3.UnitX, placement.Rotation);
                debug.Box(placement.Position, obstacle.ResolvedSize * 0.5f, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-along.Z, along.X)), obstacleColor);
            }
            else
            {
                Cylinder(debug, placement.Position, obstacle.ResolvedRadius, obstacle.ResolvedHeight, obstacleColor);
            }

            drawn++;
        }

        if (world.TryGet(entity, out NavLink link))
        {
            DrawLink(debug, world, link, placement, linkColor);
            drawn++;
        }
        else if (world.GetParent(entity) is { Id: not 0 } parent && world.TryGet(parent, out link) && link.Target == entity)
        {
            DrawLink(debug, world, link, world.ComputeWorldTransform(parent), linkColor);
            drawn++;
        }

        return drawn;
    }

    private static void DrawLink(DebugDraw debug, World world, in NavLink link, in Trs start, uint color)
    {
        Double3 end = link.Target.Id != 0 && world.IsAlive(link.Target) ? world.ComputeWorldTransform(link.Target).Position : start.TransformPoint(link.ResolvedEnd);
        NavigationSystem.DrawLink(debug, start.Position, end, link, color);
    }

    // A cylinder standing on the up axis, centred on the point: two circles and four lines between them.
    private static void Cylinder(DebugDraw debug, Double3 center, float radius, float height, uint color)
    {
        Double3 bottom = center - new Vector3(0, height / 2, 0);
        Double3 top = center + new Vector3(0, height / 2, 0);
        debug.Circle(bottom, Vector3.UnitX, Vector3.UnitZ, radius, color, 24);
        debug.Circle(top, Vector3.UnitX, Vector3.UnitZ, radius, color, 24);
        foreach (Vector3 side in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ })
        {
            debug.Line(bottom + (side * radius), top + (side * radius), color);
        }
    }

    /// <summary>With <see cref="NavigationGizmoMode.All"/>, the shapes of every navigation component that is not selected, dimly (the selected ones are drawn with the selection). Returns how many were drawn.</summary>
    public static int DrawAllShapes(DebugDraw debug, World world, NavigationGizmoMode mode, IReadOnlyList<Entity> selected, Func<Entity, bool>? include = null)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(selected);
        if (mode != NavigationGizmoMode.All)
        {
            return 0;
        }

        var chosen = new HashSet<Entity>(selected);
        int drawn = 0;
        foreach (Entity entity in world.UserEntities())
        {
            if (!chosen.Contains(entity) && (include is null || include(entity)) && HasShape(world, entity) && world.TryGet(entity, out WorldTransform placed))
            {
                drawn += DrawShapes(debug, world, entity, placed.ToTrs(), DimVolumeColor, DimAreaColor, DimObstacleColor, DimLinkColor);
            }
        }

        return drawn;
    }

    /// <summary>
    /// Draws the baked meshes <paramref name="mode"/> asks for: the polygons, their outlines and the borders of the tiles of the selected volumes, or of every volume; while the game plays also its agents, their paths and the
    /// obstacles. Returns false when nothing was asked for (the mode is off, or no volume is selected).
    /// </summary>
    public static bool DrawMeshes(NavigationSystem navigation, DebugDraw debug, World world, NavigationGizmoMode mode, IReadOnlyList<Entity> selected, Func<Entity, bool>? include = null)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(selected);
        if (mode == NavigationGizmoMode.Off)
        {
            return false;
        }

        HashSet<ulong>? only = null;
        if (mode == NavigationGizmoMode.Selected)
        {
            only = [];
            foreach (Entity entity in selected)
            {
                if (world.IsAlive(entity) && (include is null || include(entity)) && world.Has<NavMeshVolume>(entity))
                {
                    only.Add(entity.Id);
                }
            }

            if (only.Count == 0)
            {
                return false;
            }
        }
        else if (include is not null)
        {
            only = [];
            foreach (Entity entity in world.UserEntities())
            {
                if (world.Has<NavMeshVolume>(entity) && include(entity))
                {
                    only.Add(entity.Id);
                }
            }

            if (only.Count == 0)
            {
                return false;
            }
        }

        navigation.DrawDebug(debug, new NavDebugOptions { Volumes = only });
        return true;
    }
}
