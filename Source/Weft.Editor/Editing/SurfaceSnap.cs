using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>A point of a surface and the direction it faces.</summary>
/// <param name="Point">Where the ray met it, in the world.</param>
/// <param name="Normal">The unit direction out of the surface, toward the side the ray came from.</param>
public readonly record struct SurfaceHit(Double3 Point, Vector3 Normal);

/// <summary>
/// Putting the selection on what is under the pointer, as plain maths with no window. A surface is a face of a model's bounds (the same boxes picking tests), or the ground plane when no model is under the pointer.
/// </summary>
public static class SurfaceSnap
{
    /// <summary>How steeply the ray has to look down for the ground to count: nearer to level it meets the ground somewhere far off.</summary>
    private const float GroundSlope = 0.05f;

    /// <summary>
    /// The surface under the ray: the nearest face of a model's box, leaving out the entities in <paramref name="moving"/> with everything under them (a thing does not rest on itself) and a box the ray starts inside;
    /// when no box is hit, the ground (y = 0) seen from above; null when there is neither.
    /// </summary>
    public static SurfaceHit? Under(World world, PickRay ray, Func<uint, (Vector3 Min, Vector3 Max)?> boundsOf, IReadOnlyCollection<Entity> moving, Func<Entity, bool>? include = null)
    {
        var excluded = new HashSet<Entity>();
        foreach (Entity root in moving.Where(world.IsAlive))
        {
            excluded.UnionWith(world.Subtree(root));
        }

        SurfaceHit? best = null;
        double bestDistance = double.MaxValue;
        foreach (Entity entity in world.UserEntities())
        {
            if (excluded.Contains(entity) || (include is not null && !include(entity)) || !world.TryGet(entity, out WorldTransform placed) || !world.TryGet(entity, out ModelRenderer renderer) || boundsOf(renderer.Model) is not { } bounds)
            {
                continue;
            }

            Trs placement = placed.ToTrs();
            if (Picking.HitBox(ray, placement, bounds.Min, bounds.Max, out int axis, out float face) is not { } distance || axis < 0 || distance >= bestDistance)
            {
                continue;
            }

            // The face as a plane of the world: a point of it (the box's lower corner moved onto the face) and the normal (a stretched box keeps its faces square to the axes divided by the scale).
            Vector3 onFace = bounds.Min;
            Vector3 unit = Vector3.Zero;
            if (axis == 0) { onFace.X = face; unit.X = face <= bounds.Min.X ? -1f : 1f; }
            else if (axis == 1) { onFace.Y = face; unit.Y = face <= bounds.Min.Y ? -1f : 1f; }
            else { onFace.Z = face; unit.Z = face <= bounds.Min.Z ? -1f : 1f; }

            Vector3 normal = Vector3.Transform(unit / placement.Scale, placement.Rotation);
            float length = normal.Length();
            if (!float.IsFinite(length) || length == 0f)
            {
                continue;       // a box squashed to nothing along an axis has no faces to rest on
            }

            normal /= length;
            if (Vector3.Dot(normal, ray.Direction) > 0f)
            {
                normal = -normal;       // a box of no thickness (a flat floor): the side the ray sees
            }

            // The point from the plane in double: the distance from the slab test is a float, which from far away (an orthographic view) would leave the thing a little above or inside the surface.
            double facing = Vector3.Dot(ray.Direction, normal);
            Double3 point = facing < -1e-6
                ? ray.Origin + ((Double3)ray.Direction * (Double3.Dot(placement.TransformPoint(onFace) - ray.Origin, normal) / facing))
                : ray.Origin + ((Double3)ray.Direction * distance);
            best = new SurfaceHit(point, normal);
            bestDistance = distance;
        }

        if (best is not null)
        {
            return best;
        }

        if (ray.Direction.Y > -GroundSlope)
        {
            return null;
        }

        double t = -ray.Origin.Y / ray.Direction.Y;
        if (t < 0)
        {
            return null;
        }

        Double3 ground = ray.Origin + ((Double3)ray.Direction * t);
        return new SurfaceHit(new Double3(ground.X, 0, ground.Z), Vector3.UnitY);
    }

    /// <summary>
    /// Where a pivot goes so that what hangs on it rests on the surface: at the hit point, moved out along the normal until the lowest of <paramref name="offsets"/> (points of the selection relative to the pivot)
    /// along the normal touches the surface.
    /// </summary>
    public static Double3 Rest(in SurfaceHit hit, IReadOnlyList<Vector3> offsets)
    {
        float lowest = offsets.Count == 0 ? 0f : float.MaxValue;
        foreach (Vector3 offset in offsets)
        {
            lowest = MathF.Min(lowest, Vector3.Dot(offset, hit.Normal));
        }

        return hit.Point - (Double3)(hit.Normal * lowest);
    }
}

/// <summary>
/// One drag of the selection over surfaces. The selection moves as one rigid group (nothing turns), every frame worked out from where it was when the drag began, and the whole drag is one step of the history.
/// </summary>
public sealed class SurfaceDrag(EditHistory history)
{
    private TransformGesture? _gesture;
    private World? _world;
    private Vector3[] _offsets = [];
    private int _version;

    /// <summary>A drag is in progress.</summary>
    public bool Active => _gesture is not null;

    /// <summary>
    /// Starts a drag of <paramref name="topLevel"/> (the selection's top level, in selection order). The point that goes under the pointer is the group's pivot (<paramref name="pivot"/>, as for the gizmo). False when
    /// none of them has a transform.
    /// </summary>
    public bool Begin(World world, IReadOnlyList<Entity> topLevel, Entity? active, PivotMode pivot, int selectionVersion, Func<uint, (Vector3 Min, Vector3 Max)?> boundsOf)
    {
        ArgumentNullException.ThrowIfNull(world);
        End();
        TransformGesture? gesture = TransformGesture.Begin(world, topLevel, active, pivot, localAxes: false,
            entity => world.TryGet(entity, out ModelRenderer renderer) ? boundsOf(renderer.Model) : null);
        if (gesture is null)
        {
            return false;
        }

        Double3 origin = gesture.Pivot.Position;
        _offsets = [.. Picking.Extent(world, gesture.Members, boundsOf).Select(point => point.RelativeTo(origin))];
        _gesture = gesture;
        _world = world;
        _version = selectionVersion;
        history.Seal();         // a step of its own, whatever came before
        return true;
    }

    /// <summary>
    /// Moves the selection to the surface under <paramref name="ray"/> (nothing changes where there is none). The drag is dropped, and false returned, when it was cut short: the game started, the world was replaced or
    /// the selection changed.
    /// </summary>
    public bool Move(WorldRef worldRef, int selectionVersion, bool editing, PickRay ray, Func<uint, (Vector3 Min, Vector3 Max)?> boundsOf, Func<Entity, bool>? include = null)
    {
        ArgumentNullException.ThrowIfNull(worldRef);
        if (_gesture is not { } gesture)
        {
            return false;
        }

        World world = worldRef.Current;
        if (!editing || !ReferenceEquals(world, _world) || selectionVersion != _version)
        {
            End();
            return false;
        }

        if (SurfaceSnap.Under(world, ray, boundsOf, gesture.Members, include) is not { } hit)
        {
            return true;
        }

        Trs pivot = gesture.Pivot;
        pivot.Position = SurfaceSnap.Rest(hit, _offsets);
        string what = gesture.Members.Count == 1 ? world.GetName(gesture.Members[0]) ?? "entity" : $"{gesture.Members.Count} entities";
        if (SetTransformsCommand.Create(worldRef, gesture.Evaluate(pivot), $"Place {what} on a surface") is { } command)
        {
            history.Execute(command);
        }

        return true;
    }

    /// <summary>Ends the drag and seals the history.</summary>
    public void End()
    {
        if (_gesture is null)
        {
            return;
        }

        _gesture = null;
        _world = null;
        _offsets = [];
        history.Seal();
    }
}
