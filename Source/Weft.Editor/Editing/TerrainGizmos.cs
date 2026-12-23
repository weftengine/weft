using System;
using System.Numerics;
using Weft.Content.Terrain;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>
/// What the viewport draws of a selected <see cref="Terrain"/>: the box that holds its ground, from the entity's position (the terrain's -x/-z corner) along +x and +z for the asset's size, and from the lowest to the highest
/// height the ground has. The entity's rotation and scale do not count: a terrain is axis-aligned.
/// </summary>
public static class TerrainGizmos
{
    /// <summary>
    /// Outlines the box of the terrain of <paramref name="entity"/> (when it has a <see cref="Terrain"/> whose asset loads) at <paramref name="placement"/> in <paramref name="color"/>. Returns whether a box was drawn.
    /// </summary>
    public static bool DrawBounds(DebugDraw debug, World world, TerrainLibrary terrains, Entity entity, in Trs placement, uint color)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(terrains);
        if (!world.TryGet(entity, out Terrain terrain) || terrain.Asset == 0 || terrains.Find(terrain.Asset) is not { } data)
        {
            return false;
        }

        BoundsOf(data, placement.Position, out Double3 center, out Vector3 half);
        debug.Box(center, half, Quaternion.Identity, color);
        return true;
    }

    /// <summary>The centre and half extents of the box that holds the ground of <paramref name="data"/> with its corner at <paramref name="corner"/> in the world.</summary>
    public static void BoundsOf(TerrainData data, Double3 corner, out Double3 center, out Vector3 halfExtents)
    {
        ArgumentNullException.ThrowIfNull(data);
        data.NodeBounds(data.LevelCount - 1, 0, 0, out Vector3 min, out Vector3 max);
        halfExtents = (max - min) * 0.5f;
        center = new Double3(corner.X + halfExtents.X, corner.Y + min.Y + halfExtents.Y, corner.Z + halfExtents.Z);
    }
}
