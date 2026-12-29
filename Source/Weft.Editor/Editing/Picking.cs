using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;
using Weft.UI;

namespace Weft.Editor.Editing;

/// <summary>A ray in the world: the origin is a position (double), the direction a unit vector.</summary>
public readonly record struct PickRay(Double3 Origin, Vector3 Direction);

/// <summary>
/// What a ray meets first (<see cref="Picking.PickPart"/>): the <paramref name="Entity"/>, the <paramref name="Part"/> of its model that was hit (null for an entity that has no model to hit: it was its marker),
/// and the <paramref name="Distance"/> along the ray.
/// </summary>
public readonly record struct PartHit(Entity Entity, ModelPart? Part, double Distance);

/// <summary>What is under a point of the viewport: a ray through the pixel, tested against the entities' bounds on the CPU.</summary>
public static class Picking
{
    /// <summary>How big an entity that has no model is for picking (a light, a camera, an empty): a sphere of this radius, in meters, around its position.</summary>
    public const float MarkerRadius = 0.3f;

    /// <summary>
    /// The ray through a pixel of the viewport (<paramref name="pixel"/> from its top left corner, <paramref name="size"/> its size in pixels), seen by the camera. The camera looks down its
    /// forward axis; the viewport's y grows downward.
    /// </summary>
    public static PickRay RayThrough(Camera camera, Vector2 pixel, Vector2 size)
    {
        float aspect = size.X / MathF.Max(size.Y, 1f);
        float tan = MathF.Tan(camera.VerticalFov * 0.5f);
        float x = ((2f * pixel.X / MathF.Max(size.X, 1f)) - 1f) * tan * aspect;
        float y = (1f - (2f * pixel.Y / MathF.Max(size.Y, 1f))) * tan;
        Vector3 forward = camera.Forward;
        Vector3 right = camera.Right;
        Vector3 up = Vector3.Cross(right, forward);
        return new PickRay(camera.Position, Vector3.Normalize(forward + (right * x) + (up * y)));
    }

    /// <summary>
    /// The distance along the ray at which it enters an oriented box (<paramref name="min"/> to <paramref name="max"/> in the box's own space, placed in the world by <paramref name="placement"/>), or
    /// null when it misses. A non-uniform scale is exact when the box is not rotated against it, as everywhere (see <see cref="Trs"/>).
    /// </summary>
    public static double? HitBox(PickRay ray, in Trs placement, Vector3 min, Vector3 max) => HitBox(ray, placement, min, max, out _, out _);

    /// <summary>
    /// <see cref="HitBox(PickRay, in Trs, Vector3, Vector3)"/> that also says through which face of the box the ray entered: <paramref name="axis"/> (0, 1 or 2 for x, y, z of the box; -1 when the ray starts inside
    /// it) and <paramref name="face"/>, the coordinate of that face on the axis.
    /// </summary>
    public static double? HitBox(PickRay ray, in Trs placement, Vector3 min, Vector3 max, out int axis, out float face)
    {
        int entered = -1;
        float enteredAt = 0f;
        axis = -1;
        face = 0f;
        Quaternion inverse = Quaternion.Inverse(placement.Rotation);
        Double3 origin = Rotate(ray.Origin - placement.Position, inverse);
        Double3 direction = Rotate(ray.Direction, inverse);

        double near = 0;
        double far = double.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            double o = Component(origin, i);
            double d = Component(direction, i);
            double s = Component(placement.Scale, i);
            double a = Component(min, i);
            double b = Component(max, i);
            double lo = a * s;
            double hi = b * s;
            float loFace = (float)a;
            float hiFace = (float)b;
            if (lo > hi)
            {
                (lo, hi) = (hi, lo);
                (loFace, hiFace) = (hiFace, loFace);
            }

            if (Math.Abs(d) < 1e-8)
            {
                if (o < lo || o > hi)
                {
                    return null;
                }

                continue;
            }

            double t1 = (lo - o) / d;
            double t2 = (hi - o) / d;
            float entryFace = d > 0 ? loFace : hiFace;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
            }

            if (t1 > near)
            {
                near = t1;
                entered = i;
                enteredAt = entryFace;
            }

            far = Math.Min(far, t2);
            if (near > far)
            {
                return null;
            }
        }

        axis = entered;
        face = enteredAt;
        return near;
    }

    /// <summary>The distance along the ray at which it enters a sphere, or null.</summary>
    public static double? HitSphere(PickRay ray, Double3 center, float radius)
    {
        // The distance of the centre from the ray is taken from the part of the offset that is across it, in double: an orthographic view looks from kilometres away, where subtracting two large squares in float
        // would leave nothing of a radius of centimetres.
        Double3 toCenter = center - ray.Origin;
        Double3 direction = ray.Direction;
        double along = Double3.Dot(toCenter, direction) / direction.LengthSquared();
        double perpendicularSquared = (toCenter - (direction * along)).LengthSquared();
        double radiusSquared = (double)radius * radius;
        if (perpendicularSquared > radiusSquared)
        {
            return null;
        }

        double inside = Math.Sqrt(radiusSquared - perpendicularSquared);
        double entry = along - inside;
        double exit = along + inside;
        return exit < 0 ? null : Math.Max(entry, 0);
    }

    /// <summary>
    /// The user entity the ray hits first. An entity with a <see cref="ModelRenderer"/> is its model's box (from <paramref name="boundsOf"/>, which says null for a model it cannot measure: that one
    /// counts as a marker); every other entity with a <see cref="WorldTransform"/> is a small sphere. Null when nothing is hit.
    /// </summary>
    public static Entity? Pick(World world, PickRay ray, Func<uint, (Vector3 Min, Vector3 Max)?> boundsOf, IEnumerable<Entity>? candidates = null, Func<Entity, bool>? include = null)
    {
        Entity? best = null;
        double bestDistance = double.MaxValue;
        foreach (Entity entity in candidates ?? world.UserEntities())
        {
            if ((include is not null && !include(entity)) || !world.TryGet(entity, out WorldTransform placed))
            {
                continue;
            }

            Trs placement = placed.ToTrs();
            double? hit = null;
            if (world.TryGet(entity, out ModelRenderer renderer) && boundsOf(renderer.Model) is { } bounds)
            {
                hit = HitBox(ray, placement, bounds.Min, bounds.Max);
            }
            else if (world.TryGet(entity, out UiPanel panel))
            {
                Vector2 half = panel.SizeInMeters * 0.5f;
                hit = panel.Facing == (byte)UiPanelFacing.Fixed
                    ? HitBox(ray, placement, new Vector3(-half, -0.01f), new Vector3(half, 0.01f))
                    : HitSphere(ray, placement.Position, MathF.Max(half.Y * MathF.Abs(placement.Scale.Y), MarkerRadius)); // it turns with the view
            }
            else
            {
                hit = HitSphere(ray, placement.Position, MarkerRadius);
            }

            if (hit is { } distance && distance < bestDistance)
            {
                best = entity;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>
    /// The distance along the ray at which it enters the box of one mesh instance of a model (<paramref name="part"/>) when the model is placed in the world by <paramref name="placement"/>, or null when it
    /// misses. The box is oriented as the instance is, so a mesh turned inside its model is not wider than it is. A flat mesh has a thin box (a few thousandths of its size) so that a ray can hit it.
    /// </summary>
    public static double? HitPart(PickRay ray, in Trs placement, in ModelPart part)
    {
        if (!Matrix4x4.Invert(part.World, out Matrix4x4 inverse))
        {
            return null;
        }

        // The ray in the model's space and then in the mesh's: both maps are affine, so the distance along the ray is the same in all three.
        Vector3 origin = Vector3.Transform(placement.InverseTransformPoint(ray.Origin), inverse);
        Vector3 toLocal = Vector3.Transform(ray.Direction, Quaternion.Inverse(placement.Rotation)) / placement.Scale;
        Vector3 direction = Vector3.TransformNormal(toLocal, inverse);
        if (!float.IsFinite(direction.X + direction.Y + direction.Z))
        {
            return null; // the model is scaled to nothing on an axis
        }

        Vector3 pad = Vector3.Max(part.Max - part.Min, Vector3.Zero) * 0.005f + new Vector3(1e-5f);

        double near = 0;
        double far = double.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            double o = Component(origin, i);
            double d = Component(direction, i);
            double lo = Component(part.Min - pad, i);
            double hi = Component(part.Max + pad, i);
            if (Math.Abs(d) < 1e-9)
            {
                if (o < lo || o > hi)
                {
                    return null;
                }

                continue;
            }

            double t1 = (lo - o) / d;
            double t2 = (hi - o) / d;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
            }

            near = Math.Max(near, t1);
            far = Math.Min(far, t2);
            if (near > far)
            {
                return null;
            }
        }

        return near;
    }

    /// <summary>
    /// What a ray meets first among the user entities, down to the mesh instance of a model: for an entity with a <see cref="ModelRenderer"/> the nearest box of the model's parts (from
    /// <paramref name="partsOf"/>, which says null for a model it cannot read), every other entity (and a model with no parts) a small sphere as <see cref="Pick"/> has. Null when nothing is hit.
    /// </summary>
    public static PartHit? PickPart(World world, PickRay ray, Func<uint, IReadOnlyList<ModelPart>?> partsOf, IEnumerable<Entity>? candidates = null, Func<Entity, bool>? include = null)
    {
        PartHit? best = null;
        foreach (Entity entity in candidates ?? world.UserEntities())
        {
            if ((include is not null && !include(entity)) || !world.TryGet(entity, out WorldTransform placed))
            {
                continue;
            }

            Trs placement = placed.ToTrs();
            if (world.TryGet(entity, out ModelRenderer renderer) && partsOf(renderer.Model) is { Count: > 0 } parts)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    if (HitPart(ray, placement, parts[i]) is { } distance && (best is null || distance < best.Value.Distance))
                    {
                        best = new PartHit(entity, parts[i], distance);
                    }
                }
            }
            else if (HitSphere(ray, placement.Position, MarkerRadius) is { } distance && (best is null || distance < best.Value.Distance))
            {
                best = new PartHit(entity, null, distance);
            }
        }

        return best;
    }

    /// <summary>
    /// The user entities that a box dragged on the viewport selects: those whose screen-space box intersects the rectangle from <paramref name="min"/> to <paramref name="max"/> (pixels from the viewport's
    /// top left corner, <paramref name="viewportSize"/> its size) and that are in front of the camera. An entity with a <see cref="ModelRenderer"/> is its model's bounds (from <paramref name="boundsOf"/>:
    /// null for a model that cannot be measured) projected, with the part behind the camera's near plane cut off; every other entity is its origin.
    /// </summary>
    public static List<Entity> InRect(World world, Camera camera, Vector2 viewportSize, Vector2 min, Vector2 max, Func<uint, (Vector3 Min, Vector3 Max)?> boundsOf, Func<Entity, bool>? include = null)
    {
        var inside = new List<Entity>();
        float aspect = viewportSize.X / MathF.Max(viewportSize.Y, 1f);
        float tan = MathF.Tan(camera.VerticalFov * 0.5f);
        Vector3 forward = camera.Forward;
        Vector3 right = camera.Right;
        Vector3 up = Vector3.Cross(right, forward);
        float near = MathF.Max(camera.Near, 1e-3f);
        var lo = new Vector2(MathF.Min(min.X, max.X), MathF.Min(min.Y, max.Y));
        var hi = new Vector2(MathF.Max(min.X, max.X), MathF.Max(min.Y, max.Y));

        // A point of the world as (x right, y up, z ahead) from the camera.
        Vector3 ToCamera(Double3 point)
        {
            Vector3 relative = point.RelativeTo(camera.Position);
            return new Vector3(Vector3.Dot(relative, right), Vector3.Dot(relative, up), Vector3.Dot(relative, forward));
        }

        Vector2 ToPixel(Vector3 p) => new(
            ((p.X / (p.Z * tan * aspect) * 0.5f) + 0.5f) * viewportSize.X,
            (0.5f - (p.Y / (p.Z * tan) * 0.5f)) * viewportSize.Y);

        var points = new List<Vector2>(24);
        Span<Vector3> corners = stackalloc Vector3[8];
        foreach (Entity entity in world.UserEntities())
        {
            if ((include is not null && !include(entity)) || !world.TryGet(entity, out WorldTransform placed))
            {
                continue;
            }

            Trs placement = placed.ToTrs();
            points.Clear();
            if (world.TryGet(entity, out ModelRenderer renderer) && boundsOf(renderer.Model) is { } bounds)
            {
                for (int i = 0; i < 8; i++)
                {
                    var local = new Vector3((i & 1) == 0 ? bounds.Min.X : bounds.Max.X, (i & 2) == 0 ? bounds.Min.Y : bounds.Max.Y, (i & 4) == 0 ? bounds.Min.Z : bounds.Max.Z);
                    corners[i] = ToCamera(placement.TransformPoint(local));
                }

                // Each of the twelve edges (corners that differ in one bit), cut at the near plane.
                for (int i = 0; i < 8; i++)
                {
                    for (int bit = 1; bit < 8; bit <<= 1)
                    {
                        int j = i | bit;
                        if (j == i)
                        {
                            continue;
                        }

                        Vector3 a = corners[i];
                        Vector3 b = corners[j];
                        if (a.Z < near && b.Z < near)
                        {
                            continue;
                        }

                        if (a.Z < near)
                        {
                            a = Vector3.Lerp(a, b, (near - a.Z) / (b.Z - a.Z));
                        }
                        else if (b.Z < near)
                        {
                            b = Vector3.Lerp(a, b, (near - a.Z) / (b.Z - a.Z));
                        }

                        points.Add(ToPixel(a));
                        points.Add(ToPixel(b));
                    }
                }
            }
            else
            {
                Vector3 origin = ToCamera(placement.Position);
                if (origin.Z >= near)
                {
                    points.Add(ToPixel(origin));
                }
            }

            if (points.Count == 0)
            {
                continue;
            }

            var boxMin = new Vector2(float.MaxValue);
            var boxMax = new Vector2(float.MinValue);
            foreach (Vector2 p in points)
            {
                boxMin = Vector2.Min(boxMin, p);
                boxMax = Vector2.Max(boxMax, p);
            }

            if (boxMax.X >= lo.X && boxMin.X <= hi.X && boxMax.Y >= lo.Y && boxMin.Y <= hi.Y)
            {
                inside.Add(entity);
            }
        }

        return inside;
    }

    /// <summary>Where the ray meets the ground plane (y = 0), or null when it points away from it or along it: where a model dropped into the viewport lands.</summary>
    public static Double3? HitGround(PickRay ray)
    {
        if (MathF.Abs(ray.Direction.Y) < 1e-6f)
        {
            return null;
        }

        double t = -ray.Origin.Y / ray.Direction.Y;
        return t < 0 ? null : ray.Origin + ((Double3)ray.Direction * t);
    }

    /// <summary>
    /// Where something put down where the ray points should be (a model dropped into the viewport): on the ground plane, else five metres along the ray. In an orthographic view the ray starts kilometres away
    /// and, looking along the ground, never meets it near the scene: there it is the point on the upright plane through the camera's target.
    /// </summary>
    public static Double3 Placement(PickRay ray, EditorCamera camera)
    {
        if (!camera.Orthographic)
        {
            return HitGround(ray) ?? ray.Origin + (Double3)(ray.Direction * 5f);
        }

        Vector3 forward = camera.Forward;
        if (MathF.Abs(forward.Y) > 0.1f && HitGround(ray) is { } ground)
        {
            return ground;
        }

        double t = Double3.Dot(camera.Target - ray.Origin, forward) / Vector3.Dot(ray.Direction, forward);
        return ray.Origin + ((Double3)ray.Direction * t);
    }

    /// <summary>
    /// The points that bound what the entities are in the world, with everything under them: the eight corners of every model's box, and for a branch that has no model the origins in it. Used to frame a selection and
    /// to rest it on a surface.
    /// </summary>
    public static List<Double3> Extent(World world, IEnumerable<Entity> roots, Func<uint, (Vector3 Min, Vector3 Max)?> boundsOf)
    {
        var points = new List<Double3>();
        var origins = new List<Double3>();
        foreach (Entity root in roots)
        {
            if (!world.IsAlive(root))
            {
                continue;
            }

            int before = points.Count;
            origins.Clear();
            foreach (Entity entity in world.Subtree(root))
            {
                if (!world.Has<Transform>(entity))
                {
                    continue;
                }

                Trs placement = world.ComputeWorldTransform(entity);
                origins.Add(placement.Position);
                if (world.TryGet(entity, out ModelRenderer renderer) && boundsOf(renderer.Model) is { } bounds)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        points.Add(placement.TransformPoint(new Vector3((i & 1) == 0 ? bounds.Min.X : bounds.Max.X, (i & 2) == 0 ? bounds.Min.Y : bounds.Max.Y, (i & 4) == 0 ? bounds.Min.Z : bounds.Max.Z)));
                    }
                }
            }

            if (points.Count == before)
            {
                points.AddRange(origins);
            }
        }

        return points;
    }

    /// <summary>The sphere around the entities (<see cref="Extent"/>) that the camera frames, never smaller than <paramref name="minimumRadius"/>; null when none of them is anywhere.</summary>
    public static (Double3 Center, float Radius)? Sphere(World world, IEnumerable<Entity> roots, Func<uint, (Vector3 Min, Vector3 Max)?> boundsOf, float minimumRadius = 1f)
    {
        List<Double3> points = Extent(world, roots, boundsOf);
        if (points.Count == 0)
        {
            return null;
        }

        Double3 min = points[0];
        Double3 max = points[0];
        foreach (Double3 point in points)
        {
            min = Double3.Min(min, point);
            max = Double3.Max(max, point);
        }

        return ((min + max) * 0.5, MathF.Max((float)((max - min).Length() * 0.5), minimumRadius));
    }

    private static float Component(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static double Component(Double3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static Double3 Rotate(Double3 v, Quaternion q)
    {
        double x = q.X, y = q.Y, z = q.Z, w = q.W;
        double tx = 2.0 * ((y * v.Z) - (z * v.Y));
        double ty = 2.0 * ((z * v.X) - (x * v.Z));
        double tz = 2.0 * ((x * v.Y) - (y * v.X));
        return new Double3(
            v.X + (w * tx) + ((y * tz) - (z * ty)),
            v.Y + (w * ty) + ((z * tx) - (x * tz)),
            v.Z + (w * tz) + ((x * ty) - (y * tx)));
    }
}
