using System;
using System.Numerics;

namespace Weft.Physics;

/// <summary>
/// The size, center and turn of an authored <see cref="Collider"/> as the physics world makes them (a field left at 0 is fitted to the bounds of the model drawn on the entity), in one place, so that what an
/// editor draws or fits to is what <see cref="PhysicsWorld"/> builds. It needs no physics world.
/// </summary>
public static class ColliderGeometry
{
    /// <summary>The smallest size a side, a radius or a height gets: a shape of no thickness is not a shape.</summary>
    public const float MinimumSize = 0.005f;

    /// <summary>What a collider says once its zeros are filled in. Only the numbers of its <see cref="Shape"/> are meaningful.</summary>
    /// <param name="Shape">The shape.</param>
    /// <param name="Size">Box: the full size along each axis, never below <see cref="MinimumSize"/>.</param>
    /// <param name="Radius">Sphere, capsule and cylinder: the radius, never below <see cref="MinimumSize"/>.</param>
    /// <param name="Height">Capsule (end to end, with its caps) and cylinder: the height.</param>
    /// <param name="Center">Where the shape's center is, in the entity's space (the bounds' center added for each part that was fitted).</param>
    public readonly record struct Resolved(ColliderShape Shape, Vector3 Size, float Radius, float Height, Vector3 Center);

    /// <summary>Fills in the zeros of <paramref name="collider"/> from the bounds of its model (<paramref name="hasBounds"/> false: from what a shape with no model has: 1, 0.5, 2 or 1).</summary>
    /// <param name="collider">The component.</param>
    /// <param name="hasBounds">The model's bounds are known.</param>
    /// <param name="boundsMin">The model's box, its lowest corner in the model's space.</param>
    /// <param name="boundsMax">The model's box, its highest corner.</param>
    public static Resolved Resolve(in Collider collider, bool hasBounds, Vector3 boundsMin, Vector3 boundsMax)
    {
        Vector3 boundsCenter = hasBounds ? (boundsMin + boundsMax) / 2 : Vector3.Zero;
        Vector3 boundsSize = hasBounds ? boundsMax - boundsMin : Vector3.Zero;
        Vector3 center = collider.Center;
        switch (collider.Shape)
        {
            case ColliderShape.Box:
            {
                float x = Axis(collider.Size.X, boundsSize.X, 1, hasBounds, ref center.X, boundsCenter.X);
                float y = Axis(collider.Size.Y, boundsSize.Y, 1, hasBounds, ref center.Y, boundsCenter.Y);
                float z = Axis(collider.Size.Z, boundsSize.Z, 1, hasBounds, ref center.Z, boundsCenter.Z);
                return new Resolved(ColliderShape.Box, new Vector3(x, y, z), 0, 0, center);
            }

            case ColliderShape.Sphere:
            {
                float radius = collider.Radius;
                if (radius <= 0)
                {
                    radius = hasBounds ? Math.Max(boundsSize.X, Math.Max(boundsSize.Y, boundsSize.Z)) / 2 : 0.5f;
                    center += boundsCenter;
                }

                return new Resolved(ColliderShape.Sphere, Vector3.Zero, Math.Max(radius, MinimumSize), 0, center);
            }

            case ColliderShape.Capsule:
            case ColliderShape.Cylinder:
            {
                bool capsule = collider.Shape == ColliderShape.Capsule;
                float radius = collider.Radius;
                if (radius <= 0)
                {
                    radius = hasBounds ? Math.Max(boundsSize.X, boundsSize.Z) / 2 : 0.5f;
                    center.X += boundsCenter.X;
                    center.Z += boundsCenter.Z;
                }

                float height = collider.Height;
                if (height <= 0)
                {
                    height = hasBounds ? boundsSize.Y : capsule ? 2 : 1;
                    center.Y += boundsCenter.Y;
                }

                return new Resolved(collider.Shape, Vector3.Zero, Math.Max(radius, MinimumSize), Math.Max(height, MinimumSize), center);
            }

            default:
                return new Resolved(collider.Shape, Vector3.Zero, 0, 0, center);
        }
    }

    /// <summary>The turn of the collider's shape around the entity's origin: its <see cref="Collider.Rotation"/> (Euler angles in degrees) as a quaternion; the identity for none.</summary>
    public static Quaternion TurnOf(in Collider collider)
    {
        if (collider.Rotation == Vector3.Zero)
        {
            return Quaternion.Identity;
        }

        const float ToRadians = MathF.PI / 180;
        return Quaternion.CreateFromYawPitchRoll(collider.Rotation.Y * ToRadians, collider.Rotation.X * ToRadians, collider.Rotation.Z * ToRadians);
    }

    // One side of a box: what the component says, else the model's bounds (the box is then centered on them), else the fallback.
    private static float Axis(float size, float bounds, float fallback, bool hasBounds, ref float center, float boundsCenter)
    {
        if (size != 0)
        {
            return Math.Max(Math.Abs(size), MinimumSize);
        }

        if (!hasBounds)
        {
            return fallback;
        }

        center += boundsCenter;
        return Math.Max(bounds, MinimumSize);
    }
}
