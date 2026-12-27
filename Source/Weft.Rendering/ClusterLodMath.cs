using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>
/// The choice of a mesh's clusters (Docs/engine/graphics/cluster-lod.md), as <c>cull.slang</c> makes it for every cluster of every instance drawn by clusters: a cluster is drawn when its own error, seen from the
/// camera, is at most the threshold and its parent's is over it. The same arithmetic in the same order, for the tests.
/// </summary>
internal static class ClusterLodMath
{
    /// <summary>
    /// What the cull pass needs for the choice (<see cref="GpuCullData.Lod"/>): the pixels a unit of error covers at a distance of 1 (half the image's height over the tangent of half the field of view), the nearest
    /// distance an error is seen from (the camera's near plane: a sphere the camera is in is seen from there), and the threshold in pixels.
    /// </summary>
    public static Vector4 Parameters(Matrix4x4 projection, uint height, float near, float thresholdPixels) =>
        new(MathF.Abs(projection.M22) * height * 0.5f, near, 0f, thresholdPixels);

    /// <summary>The largest scale of <paramref name="world"/>'s axes (its rows): what a length of the mesh becomes at most.</summary>
    public static float Scale(in Matrix4x4 world) =>
        MathF.Max(MathF.Max(new Vector3(world.M11, world.M12, world.M13).Length(), new Vector3(world.M21, world.M22, world.M23).Length()), new Vector3(world.M31, world.M32, world.M33).Length());

    /// <summary>
    /// How many pixels <paramref name="error"/> (in the mesh's units) covers, seen from the camera (at the origin of <paramref name="world"/>'s space, which is camera-relative) at the nearest point of
    /// <paramref name="sphere"/>: 0 for no error, infinite for an infinite one.
    /// </summary>
    public static float ProjectedError(Vector4 sphere, float error, in Matrix4x4 world, float scale, Vector4 lod)
    {
        if (error <= 0f)
        {
            return 0f;
        }

        if (float.IsPositiveInfinity(error))
        {
            return error;
        }

        Vector3 center = Vector3.Transform(new Vector3(sphere.X, sphere.Y, sphere.Z), world);
        float distance = MathF.Max(center.Length() - (sphere.W * scale), lod.Y);
        return error * scale * lod.X / distance;
    }

    /// <summary>Whether <paramref name="cluster"/> of a mesh placed by <paramref name="world"/> is drawn.</summary>
    public static bool IsDrawn(in GpuLodCluster cluster, in Matrix4x4 world, Vector4 lod)
    {
        float scale = Scale(world);
        return ProjectedError(cluster.Bounds, cluster.Error, world, scale, lod) <= lod.W && ProjectedError(cluster.ParentBounds, cluster.ParentError, world, scale, lod) > lod.W;
    }

    /// <summary>
    /// The most clusters of <paramref name="level"/> that can be drawn of a mesh whose centre is <paramref name="distance"/> from the camera: 0 when the camera's choice can take none of them. Never fewer than
    /// <see cref="IsDrawn"/> takes: every sphere is thought to be as near, or as far, as the furthest of the level lets it be, with a little to spare for rounding.
    /// </summary>
    public static uint MostDrawn(in LodLevel level, float distance, float scale, Vector4 lod)
    {
        float farthest = MathF.Max(distance + (level.Reach * scale), lod.Y);
        if (level.MinError * scale * lod.X / farthest * 0.999f > lod.W)
        {
            return 0; // all of them are too coarse
        }

        float nearest = MathF.Max(distance - (level.ParentReach * scale), lod.Y);
        return level.MaxParentError * scale * lod.X / nearest * 1.001f <= lod.W ? level.Roots : level.Count; // or what replaces them is good enough
    }
}
