using System;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>Draws an arrow in the viewport along the force direction (acceleration, or wind when it has strength) of a selected <see cref="ForceZone"/>.</summary>
public static class ForceZoneGizmos
{
    /// <summary>The length of the arrow drawn for a directional force zone, in metres.</summary>
    public const float ArrowLength = 1.5f;

    /// <summary>Draws the arrow of <paramref name="entity"/>'s <see cref="ForceZone"/> at <paramref name="placement"/> if it has one; returns true when an arrow was drawn.</summary>
    public static bool Draw(DebugDraw debug, World world, Entity entity, in Trs placement, uint color)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        return world.TryGet(entity, out ForceZone zone) && Draw(debug, in zone, in placement, color);
    }

    /// <summary>Draws the arrow of <paramref name="zone"/> at <paramref name="placement"/>; returns true when it has a finite acceleration or wind direction to show.</summary>
    public static bool Draw(DebugDraw debug, in ForceZone zone, in Trs placement, uint color)
    {
        ArgumentNullException.ThrowIfNull(debug);
        if (!TryGetDirection(in zone, out Vector3 localDir))
        {
            return false;
        }

        Vector3 worldDir = Vector3.Transform(localDir, placement.Rotation);
        float lenSq = worldDir.LengthSquared();
        if (!IsFinite(worldDir) || !(lenSq > 1e-8f))
        {
            return false;
        }

        worldDir /= MathF.Sqrt(lenSq);
        uint drawColor = zone.Disabled ? DebugColor.Gray : color;
        debug.Arrow(placement.Position, placement.Position + (Double3)(worldDir * ArrowLength), drawColor);
        return true;
    }

    private static bool TryGetDirection(in ForceZone zone, out Vector3 direction)
    {
        if (IsFinite(zone.Acceleration) && zone.Acceleration.LengthSquared() > 1e-6f)
        {
            direction = Vector3.Normalize(zone.Acceleration);
            return true;
        }

        if (float.IsFinite(zone.WindStrength) && zone.WindStrength > 0f && IsFinite(zone.Wind) && zone.Wind.LengthSquared() > 1e-6f)
        {
            direction = Vector3.Normalize(zone.Wind);
            return true;
        }

        direction = Vector3.Zero;
        return false;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
