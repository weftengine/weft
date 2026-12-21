using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;

namespace Weft.Rendering;

/// <summary>One directional shadow cascade computed for a frame.</summary>
/// <param name="ViewProj">Row-major view-projection matrix transforming camera-relative world positions into clip space (reverse-Z, Vulkan Y-down).</param>
/// <param name="LightView">Row-major rotation matrix from camera-relative world space into light space (+Z toward the sun).</param>
/// <param name="Left">Minimum X extent in light space.</param>
/// <param name="Right">Maximum X extent in light space.</param>
/// <param name="Bottom">Minimum Y extent in light space.</param>
/// <param name="Top">Maximum Y extent in light space.</param>
/// <param name="ZMin">Minimum Z extent in light space (farthest from the sun, reverse-Z 0).</param>
/// <param name="ZMax">Maximum Z extent in light space (closest to the sun, reverse-Z 1).</param>
/// <param name="SplitFar">Camera view-space distance where this cascade ends.</param>
/// <param name="WorldTexelSize">World-space width of one shadow texel.</param>
public readonly record struct CascadeData(
    Matrix4x4 ViewProj,
    Matrix4x4 LightView,
    float Left,
    float Right,
    float Bottom,
    float Top,
    float ZMin,
    float ZMax,
    float SplitFar,
    float WorldTexelSize);

/// <summary>A local (spot or point-face) shadow tile packed into the local shadow atlas.</summary>
/// <param name="LightIndex">Index of the owning light in the frame's local light buffer.</param>
/// <param name="Face">0 for a spot light; 0..5 (<c>+X, -X, +Y, -Y, +Z, -Z</c>) for a point light.</param>
/// <param name="TileX">Left pixel coordinate of the tile in the atlas.</param>
/// <param name="TileY">Top pixel coordinate of the tile in the atlas.</param>
/// <param name="AtlasRect">Normalized UV transform <c>(u0, v0, uScale, vScale)</c> in the atlas.</param>
/// <param name="ViewProj">Row-major view-projection matrix in camera-relative world space.</param>
/// <param name="WorldTexelScale">Texel width per unit distance (<c>2 * tan(fov / 2) / tileSize</c>).</param>
/// <param name="Position">Camera-relative position of the light (used for caster culling).</param>
/// <param name="Radius">Effective culling radius of the light.</param>
public readonly record struct LocalShadowTile(
    int LightIndex,
    int Face,
    int TileX,
    int TileY,
    Vector4 AtlasRect,
    Matrix4x4 ViewProj,
    float WorldTexelScale,
    Vector3 Position,
    float Radius);

/// <summary>Pure math for cascaded directional shadow maps and local spot/point shadow atlas packing.</summary>
public static class ShadowMath
{
    /// <summary>Number of directional shadow cascades.</summary>
    public const int CascadeCount = 4;

    /// <summary>Number of cube faces allocated per shadow-casting point light.</summary>
    public const int PointFaceCount = 6;

    // 0: +X, 1: -X, 2: +Y, 3: -Y, 4: +Z, 5: -Z
    private static readonly (Vector3 Forward, Vector3 Up)[] s_pointFaces =
    [
        (Vector3.UnitX, Vector3.UnitY),
        (-Vector3.UnitX, Vector3.UnitY),
        (Vector3.UnitY, -Vector3.UnitZ),
        (-Vector3.UnitY, Vector3.UnitZ),
        (Vector3.UnitZ, Vector3.UnitY),
        (-Vector3.UnitZ, Vector3.UnitY),
    ];

    /// <summary>
    /// Computes Practical Split Scheme (PSSM) cascade boundaries in view space between <paramref name="near"/> and <paramref name="shadowFar"/>.
    /// Writes <see cref="CascadeCount"/> + 1 distances into <paramref name="splits"/>.
    /// </summary>
    public static void ComputeSplitDistances(float near, float shadowFar, float lambda, Span<float> splits)
    {
        if (splits.Length < CascadeCount + 1)
        {
            throw new ArgumentException($"Expected at least {CascadeCount + 1} split slots.", nameof(splits));
        }

        float n = MathF.Max(near, 0.01f);
        float f = MathF.Max(shadowFar, n + 1f);
        float l = Math.Clamp(lambda, 0f, 1f);

        splits[0] = n;
        for (int i = 1; i < CascadeCount; i++)
        {
            float p = i / (float)CascadeCount;
            float log = n * MathF.Pow(f / n, p);
            float uniform = n + ((f - n) * p);
            splits[i] = (l * log) + ((1f - l) * uniform);
        }

        splits[CascadeCount] = f;
    }

    /// <summary>
    /// Computes the exact minimal bounding sphere along the view axis for a perspective frustum slice from <paramref name="z0"/> to <paramref name="z1"/>.
    /// The radius depends only on the slice distances, FOV, and aspect ratio, keeping world texel size invariant under camera rotation and translation.
    /// </summary>
    public static (float CenterDistance, float Radius) ComputeSliceBoundingSphere(float verticalFov, float aspect, float z0, float z1)
    {
        float nearZ = MathF.Min(z0, z1);
        float farZ = MathF.Max(z0, z1);
        float tanY = MathF.Tan(verticalFov * 0.5f);
        float tanX = tanY * MathF.Max(aspect, 0.01f);
        float k2 = (tanX * tanX) + (tanY * tanY);

        float zc = 0.5f * (1f + k2) * (nearZ + farZ);
        float radius;
        if (zc > farZ)
        {
            zc = farZ;
            radius = MathF.Sqrt(k2) * farZ;
        }
        else
        {
            float dz = farZ - zc;
            radius = MathF.Sqrt((dz * dz) + (k2 * farZ * farZ));
        }

        // Quantize radius slightly upward to avoid float noise varying texelSize between frames.
        radius = MathF.Max(0.25f, MathF.Ceiling(radius * 16f) / 16f);
        return (zc, radius);
    }

    /// <summary>Builds a right-handed orthonormal light basis where +Z points toward the sun (<paramref name="toSun"/>).</summary>
    public static (Vector3 Right, Vector3 Up, Vector3 ForwardToSun, Matrix4x4 LightView) LightBasis(Vector3 toSun)
    {
        Vector3 z = toSun.LengthSquared() > 1e-12f ? Vector3.Normalize(toSun) : Vector3.UnitY;
        Vector3 upRef = MathF.Abs(z.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        Vector3 x = Vector3.Normalize(Vector3.Cross(upRef, z));
        Vector3 y = Vector3.Cross(z, x);

        // Row-vector rotation: (v * view) = (dot(v, x), dot(v, y), dot(v, z))
        var view = new Matrix4x4(
            x.X, y.X, z.X, 0f,
            x.Y, y.Y, z.Y, 0f,
            x.Z, y.Z, z.Z, 0f,
            0f, 0f, 0f, 1f);
        return (x, y, z, view);
    }

    /// <summary>
    /// Row-major reverse-Z orthographic projection (Vulkan Y-down): <paramref name="zMax"/> (closest to light) maps to 1 and <paramref name="zMin"/> (farthest) maps to 0.
    /// </summary>
    public static Matrix4x4 OrthoReverseZ(float left, float right, float bottom, float top, float zMin, float zMax)
    {
        float invWidth = 1f / (right - left);
        float invHeight = 1f / (top - bottom);
        float invDepth = 1f / (zMax - zMin);
        return new Matrix4x4(
            2f * invWidth, 0f, 0f, 0f,
            0f, -2f * invHeight, 0f, 0f,
            0f, 0f, invDepth, 0f,
            -(right + left) * invWidth, (top + bottom) * invHeight, -zMin * invDepth, 1f);
    }

    /// <summary>
    /// Row-major reverse-Z perspective projection with a finite far plane (Vulkan Y-down): <paramref name="near"/> maps to 1 and <paramref name="far"/> maps to 0.
    /// </summary>
    public static Matrix4x4 PerspectiveReverseZ(float verticalFov, float aspect, float near, float far)
    {
        float f = 1f / MathF.Tan(verticalFov * 0.5f);
        float invRange = 1f / (far - near);
        return new Matrix4x4(
            f / aspect, 0f, 0f, 0f,
            0f, -f, 0f, 0f,
            0f, 0f, near * invRange, -1f,
            0f, 0f, (near * far) * invRange, 0f);
    }

    /// <summary>
    /// Computes a stabilized directional shadow cascade over the camera frustum slice [<paramref name="z0"/>, <paramref name="z1"/>].
    /// Snapping is performed in double precision using world coordinates so shadows do not shimmer under camera translation or far from the origin.
    /// </summary>
    public static CascadeData ComputeDirectionalCascade(Camera camera, float aspect, Vector3 toSun, float z0, float z1, int resolution, float sceneMaxLightZ)
    {
        (float zc, float radius) = ComputeSliceBoundingSphere(camera.VerticalFov, aspect, z0, z1);
        (Vector3 xAxis, Vector3 yAxis, _, Matrix4x4 lightView) = LightBasis(toSun);

        Vector3 centerCamRel = camera.Forward * zc;
        Double3 worldCenter = camera.Position + new Double3(centerCamRel.X, centerCamRel.Y, centerCamRel.Z);

        double texelSize = (2.0 * radius) / Math.Max(resolution, 1);
        double worldLsX = (worldCenter.X * xAxis.X) + (worldCenter.Y * xAxis.Y) + (worldCenter.Z * xAxis.Z);
        double worldLsY = (worldCenter.X * yAxis.X) + (worldCenter.Y * yAxis.Y) + (worldCenter.Z * yAxis.Z);
        double snappedLsX = Math.Round(worldLsX / texelSize) * texelSize;
        double snappedLsY = Math.Round(worldLsY / texelSize) * texelSize;

        Vector3 c = Vector3.Transform(centerCamRel, lightView);
        c.X += (float)(snappedLsX - worldLsX);
        c.Y += (float)(snappedLsY - worldLsY);

        float left = c.X - radius;
        float right = c.X + radius;
        float bottom = c.Y - radius;
        float top = c.Y + radius;

        // Extend upstream depth bound (+Z toward sun) with bias headroom so tall occluders behind the camera still cast shadows.
        float zMin = c.Z - radius;
        float zHeadroom = MathF.Max(2f, (float)texelSize * 4f);
        float upstreamLimit = c.Z + MathF.Max(radius * 4f, 2000f);
        float zMax = MathF.Max(c.Z + radius, MathF.Min(sceneMaxLightZ + zHeadroom, upstreamLimit));

        Matrix4x4 proj = OrthoReverseZ(left, right, bottom, top, zMin, zMax);
        return new CascadeData(lightView * proj, lightView, left, right, bottom, top, zMin, zMax, z1, (float)texelSize);
    }

    /// <summary>Computes the shadow view-projection matrix and world texel scale for a camera-relative spot light.</summary>
    public static (Matrix4x4 ViewProj, float WorldTexelScale) SpotShadowViewProj(Vector3 positionCamRel, Vector3 direction, float outerCone, float radius, int tileSize)
    {
        float fov = Math.Clamp(outerCone * 2f, 0.05f, MathF.PI - 0.05f);
        float near = Math.Clamp(radius * 0.001f, 0.02f, 0.1f);
        float far = MathF.Max(radius, near + 0.1f);
        Vector3 dir = direction.LengthSquared() > 1e-12f ? Vector3.Normalize(direction) : -Vector3.UnitY;
        Vector3 up = MathF.Abs(dir.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        Matrix4x4 view = Matrix4x4.CreateLookAt(positionCamRel, positionCamRel + dir, up);
        Matrix4x4 proj = PerspectiveReverseZ(fov, 1f, near, far);
        float texelScale = 2f * MathF.Tan(fov * 0.5f) / Math.Max(tileSize, 1);
        return (view * proj, texelScale);
    }

    /// <summary>Computes the shadow view-projection matrix and world texel scale for one face (<c>0..5</c>) of a camera-relative point light.</summary>
    public static (Matrix4x4 ViewProj, float WorldTexelScale) PointShadowViewProj(Vector3 positionCamRel, int face, float radius, int tileSize)
    {
        (Vector3 forward, Vector3 up) = s_pointFaces[face];
        // Slight guard-band FOV widening ensures bilinear PCF at cube face seams samples real neighboring depth inside the tile.
        float fov = 2f * MathF.Atan(tileSize / (float)Math.Max(tileSize - 4, 8));
        float near = Math.Clamp(radius * 0.001f, 0.02f, 0.1f);
        float far = MathF.Max(radius, near + 0.1f);
        Matrix4x4 view = Matrix4x4.CreateLookAt(positionCamRel, positionCamRel + forward, up);
        Matrix4x4 proj = PerspectiveReverseZ(fov, 1f, near, far);
        float texelScale = 2f * MathF.Tan(fov * 0.5f) / Math.Max(tileSize, 1);
        return (view * proj, texelScale);
    }

    /// <summary>
    /// Selects the closest shadow-casting local lights and packs their shadow tiles (1 per spot, 6 per point) into the atlas grid.
    /// Returns the packed tiles; <paramref name="lightBaseTile"/> maps each light index to its base entry index in the returned list (or <c>-1</c> if unshadowed). At most <paramref name="maxLights"/> lights get tiles
    /// (the closest ones: the cull pass has a view of commands for each, see <c>DrawRanges.LocalViewBudget</c>).
    /// </summary>
    public static List<LocalShadowTile> AllocateLocalShadowTiles(
        IReadOnlyList<GpuLight> lights,
        IReadOnlyList<bool> castsShadows,
        int lightCount,
        int atlasSize,
        int tileSize,
        Span<int> lightBaseTile,
        int maxLights = int.MaxValue)
    {
        lightBaseTile.Fill(-1);
        int lightsWithTiles = 0;
        var tiles = new List<LocalShadowTile>();
        if (atlasSize <= 0 || tileSize <= 0 || atlasSize < tileSize)
        {
            return tiles;
        }

        int tilesPerRow = atlasSize / tileSize;
        int maxTiles = tilesPerRow * tilesPerRow;
        if (maxTiles == 0)
        {
            return tiles;
        }

        int count = Math.Min(lightCount, Math.Min(lights.Count, castsShadows.Count));
        var candidates = new List<(int Index, float DistSq)>(count);
        for (int i = 0; i < count; i++)
        {
            if (castsShadows[i] && lights[i].PositionRadius.W > 0f)
            {
                Vector3 pos = new(lights[i].PositionRadius.X, lights[i].PositionRadius.Y, lights[i].PositionRadius.Z);
                candidates.Add((i, pos.LengthSquared()));
            }
        }

        candidates.Sort((a, b) =>
        {
            int cmp = a.DistSq.CompareTo(b.DistSq);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        float invAtlas = 1f / atlasSize;
        float uvScale = tileSize * invAtlas;
        int nextTile = 0;

        foreach ((int index, _) in candidates)
        {
            if (nextTile >= maxTiles || lightsWithTiles >= maxLights)
            {
                break;
            }

            GpuLight light = lights[index];
            bool isSpot = light.ColorType.W > 0.5f;
            int needed = isSpot ? 1 : PointFaceCount;
            if (nextTile + needed > maxTiles)
            {
                // Keep scanning: a spot light requiring 1 tile might still fit even if a 6-face point light does not.
                continue;
            }

            Vector3 position = new(light.PositionRadius.X, light.PositionRadius.Y, light.PositionRadius.Z);
            float radius = light.PositionRadius.W;
            lightBaseTile[index] = tiles.Count;
            lightsWithTiles++;

            if (isSpot)
            {
                int tileX = (nextTile % tilesPerRow) * tileSize;
                int tileY = (nextTile / tilesPerRow) * tileSize;
                nextTile++;
                var direction = new Vector3(light.DirectionCone.X, light.DirectionCone.Y, light.DirectionCone.Z);
                float outerCone = MathF.Acos(Math.Clamp(light.DirectionCone.W, -1f, 1f));
                (Matrix4x4 vp, float texelScale) = SpotShadowViewProj(position, direction, outerCone, radius, tileSize);
                tiles.Add(new LocalShadowTile(index, 0, tileX, tileY, new Vector4(tileX * invAtlas, tileY * invAtlas, uvScale, uvScale), vp, texelScale, position, radius));
            }
            else
            {
                for (int face = 0; face < PointFaceCount; face++)
                {
                    int tileX = (nextTile % tilesPerRow) * tileSize;
                    int tileY = (nextTile / tilesPerRow) * tileSize;
                    nextTile++;
                    (Matrix4x4 vp, float texelScale) = PointShadowViewProj(position, face, radius, tileSize);
                    tiles.Add(new LocalShadowTile(index, face, tileX, tileY, new Vector4(tileX * invAtlas, tileY * invAtlas, uvScale, uvScale), vp, texelScale, position, radius));
                }
            }
        }

        return tiles;
    }

    /// <summary>Tests whether a camera-relative AABB overlaps a directional cascade's orthographic volume.</summary>
    public static bool IntersectsOrtho(Vector3 center, Vector3 extents, in CascadeData cascade)
    {
        Vector3 lightCenter = Vector3.Transform(center, cascade.LightView);
        Vector3 lightExtents = RenderScene.WorldExtents(extents, cascade.LightView);
        return (lightCenter.X + lightExtents.X) >= cascade.Left
            && (lightCenter.X - lightExtents.X) <= cascade.Right
            && (lightCenter.Y + lightExtents.Y) >= cascade.Bottom
            && (lightCenter.Y - lightExtents.Y) <= cascade.Top
            && (lightCenter.Z + lightExtents.Z) >= cascade.ZMin
            && (lightCenter.Z - lightExtents.Z) <= cascade.ZMax;
    }

    /// <summary>Tests whether a camera-relative AABB intersects a sphere.</summary>
    public static bool IntersectsSphere(Vector3 boxCenter, Vector3 boxExtents, Vector3 sphereCenter, float sphereRadius)
    {
        Vector3 delta = Vector3.Max(Vector3.Abs(sphereCenter - boxCenter) - boxExtents, Vector3.Zero);
        return delta.LengthSquared() <= (sphereRadius * sphereRadius);
    }
}
