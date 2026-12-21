using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Unit tests for shadow cascade splits, texel stabilization, reverse-Z matrices, and atlas packing. No GPU.</summary>
public class ShadowMathTests
{
    [Fact]
    public void PssmSplitsAreMonotonicAndRespectLambdaEndpoints()
    {
        Span<float> uniform = stackalloc float[ShadowMath.CascadeCount + 1];
        Span<float> log = stackalloc float[ShadowMath.CascadeCount + 1];
        Span<float> mixed = stackalloc float[ShadowMath.CascadeCount + 1];

        ShadowMath.ComputeSplitDistances(0.1f, 160f, 0f, uniform);
        ShadowMath.ComputeSplitDistances(0.1f, 160f, 1f, log);
        ShadowMath.ComputeSplitDistances(0.1f, 160f, 0.75f, mixed);

        Assert.Equal(0.1f, uniform[0], 1e-5f);
        Assert.Equal(160f, uniform[^1], 1e-5f);
        Assert.Equal(40.075f, uniform[1], 1e-3f);
        Assert.Equal(80.05f, uniform[2], 1e-3f);

        for (int i = 0; i < ShadowMath.CascadeCount; i++)
        {
            Assert.True(uniform[i] < uniform[i + 1]);
            Assert.True(log[i] < log[i + 1]);
            Assert.True(mixed[i] < mixed[i + 1]);
        }

        Assert.True(log[1] < mixed[1] && mixed[1] < uniform[1]);
    }

    [Theory]
    [InlineData(60f, 16f / 9f, 0.1f, 10f)]
    [InlineData(60f, 16f / 9f, 10f, 50f)]
    [InlineData(110f, 2.0f, 0.1f, 5f)]
    public void SliceBoundingSphereContainsAllEightFrustumCorners(float fovDegrees, float aspect, float z0, float z1)
    {
        float fov = fovDegrees * MathF.PI / 180f;
        (float zc, float radius) = ShadowMath.ComputeSliceBoundingSphere(fov, aspect, z0, z1);

        float tanY = MathF.Tan(fov * 0.5f);
        float tanX = tanY * aspect;
        var center = new Vector3(0f, 0f, -zc);

        float[] zs = [z0, z1];
        foreach (float z in zs)
        {
            for (int sx = -1; sx <= 1; sx += 2)
            {
                for (int sy = -1; sy <= 1; sy += 2)
                {
                    var corner = new Vector3(sx * z * tanX, sy * z * tanY, -z);
                    float dist = Vector3.Distance(corner, center);
                    Assert.True(dist <= radius + 1e-4f, $"corner {corner} outside sphere radius {radius} (dist {dist})");
                }
            }
        }
    }

    [Fact]
    public void OrthoAndPerspectiveReverseZMapNearToOneAndFarToZero()
    {
        Matrix4x4 ortho = ShadowMath.OrthoReverseZ(-10f, 10f, -10f, 10f, -20f, 30f);
        Vector4 orthoNear = Vector4.Transform(new Vector4(0f, 10f, 30f, 1f), ortho);
        Vector4 orthoFar = Vector4.Transform(new Vector4(0f, -10f, -20f, 1f), ortho);
        Assert.Equal(1f, orthoNear.Z / orthoNear.W, 1e-5f);
        Assert.Equal(-1f, orthoNear.Y / orthoNear.W, 1e-5f); // top -> NDC -1 (Vulkan Y-down)
        Assert.Equal(0f, orthoFar.Z / orthoFar.W, 1e-5f);
        Assert.Equal(1f, orthoFar.Y / orthoFar.W, 1e-5f);   // bottom -> NDC +1

        Matrix4x4 persp = ShadowMath.PerspectiveReverseZ(MathF.PI / 2f, 1f, 0.5f, 50f);
        Vector4 perspNear = Vector4.Transform(new Vector4(0f, 0.5f, -0.5f, 1f), persp);
        Vector4 perspFar = Vector4.Transform(new Vector4(0f, -50f, -50f, 1f), persp);
        Assert.Equal(1f, perspNear.Z / perspNear.W, 1e-5f);
        Assert.Equal(-1f, perspNear.Y / perspNear.W, 1e-5f);
        Assert.Equal(0f, perspFar.Z / perspFar.W, 1e-5f);
        Assert.Equal(1f, perspFar.Y / perspFar.W, 1e-5f);
    }

    [Fact]
    public void DirectionalCascadeSnapsStaticWorldPointsToTexelGridNearAndFarFromOrigin()
    {
        Vector3 toSun = Vector3.Normalize(new Vector3(0.37f, 0.88f, -0.29f));
        const int resolution = 1024;
        const float aspect = 16f / 9f;

        Double3[] bases = [Double3.Zero, new Double3(10_000_000, 250, -10_000_000)];
        foreach (Double3 worldBase in bases)
        {
            Double3 targetWorld = worldBase + new Double3(2.5, 0.0, -4.25);

            var cam0 = new Camera { Position = worldBase + new Double3(0, 4, 8), Yaw = 0.25f, Pitch = -0.35f };
            CascadeData c0 = ShadowMath.ComputeDirectionalCascade(cam0, aspect, toSun, 0.1f, 30f, resolution, 50f);

            var cam1 = new Camera { Position = cam0.Position + new Double3(0.037, -0.019, 0.061), Yaw = 0.25f, Pitch = -0.35f };
            CascadeData c1 = ShadowMath.ComputeDirectionalCascade(cam1, aspect, toSun, 0.1f, 30f, resolution, 50f);

            var camRot = new Camera { Position = cam0.Position, Yaw = 1.15f, Pitch = 0.2f };
            CascadeData cRot = ShadowMath.ComputeDirectionalCascade(camRot, aspect, toSun, 0.1f, 30f, resolution, 50f);

            Assert.Equal(c0.WorldTexelSize, c1.WorldTexelSize);
            Assert.Equal(c0.WorldTexelSize, cRot.WorldTexelSize);

            static Vector2 ShadowTexelFrac(Double3 worldPoint, Camera cam, in CascadeData cascade, int res)
            {
                Vector3 rel = worldPoint.RelativeTo(cam.Position);
                Vector4 clip = Vector4.Transform(new Vector4(rel, 1f), cascade.ViewProj);
                Vector2 uv = (new Vector2(clip.X, clip.Y) / clip.W * 0.5f) + new Vector2(0.5f);
                Vector2 texel = uv * res;
                return new Vector2(texel.X - MathF.Floor(texel.X), texel.Y - MathF.Floor(texel.Y));
            }

            Vector2 f0 = ShadowTexelFrac(targetWorld, cam0, c0, resolution);
            Vector2 f1 = ShadowTexelFrac(targetWorld, cam1, c1, resolution);
            static float WrapDiff(float a, float b)
            {
                float d = MathF.Abs(a - b);
                return MathF.Min(d, 1f - d);
            }

            Assert.True(WrapDiff(f0.X, f1.X) < 1e-3f, $"X sub-texel drift {f0.X} -> {f1.X} at {worldBase}");
            Assert.True(WrapDiff(f0.Y, f1.Y) < 1e-3f, $"Y sub-texel drift {f0.Y} -> {f1.Y} at {worldBase}");
        }
    }

    [Fact]
    public void LocalAtlasPacksClosestLightsAndSkipsPointLightThatExceedsRemainingTiles()
    {
        // 2x2 grid = 4 tiles at atlasSize=1024, tileSize=512
        var lights = new List<GpuLight>
        {
            SceneRenderer.ToGpu(Content.LightKind.Point, new Vector3(0, 0, 2), Vector3.UnitY, Vector3.One, 50f, 10f, 0f, 0f),     // idx 0: dist 2, needs 6 tiles (won't fit in 4)
            SceneRenderer.ToGpu(Content.LightKind.Spot, new Vector3(0, 0, 5), -Vector3.UnitZ, Vector3.One, 50f, 10f, 0.2f, 0.5f), // idx 1: dist 5, needs 1 tile
            SceneRenderer.ToGpu(Content.LightKind.Spot, new Vector3(0, 0, 3), -Vector3.UnitZ, Vector3.One, 50f, 10f, 0.2f, 0.5f), // idx 2: dist 3, needs 1 tile
            SceneRenderer.ToGpu(Content.LightKind.Spot, new Vector3(0, 0, 1), -Vector3.UnitZ, Vector3.One, 50f, 10f, 0.2f, 0.5f), // idx 3: dist 1, unshadowed
        };
        bool[] casts = [true, true, true, false];
        Span<int> baseTile = stackalloc int[lights.Count];

        List<LocalShadowTile> tiles = ShadowMath.AllocateLocalShadowTiles(lights, casts, lights.Count, atlasSize: 1024, tileSize: 512, baseTile);

        Assert.Equal(-1, baseTile[0]);
        Assert.Equal(1, baseTile[1]);
        Assert.Equal(0, baseTile[2]); // idx 2 is closer than idx 1 so it gets tile 0
        Assert.Equal(-1, baseTile[3]);
        Assert.Equal(2, tiles.Count);
        Assert.Equal(new Vector4(0f, 0f, 0.5f, 0.5f), tiles[0].AtlasRect);
        Assert.Equal(new Vector4(0.5f, 0f, 0.5f, 0.5f), tiles[1].AtlasRect);
    }

    [Fact]
    public void LocalAtlasGivesTilesToNoMoreLightsThanItIsAskedFor()
    {
        var lights = new List<GpuLight>();
        for (int i = 0; i < 5; i++)
        {
            lights.Add(SceneRenderer.ToGpu(Content.LightKind.Spot, new Vector3(0, 0, 1 + i), -Vector3.UnitZ, Vector3.One, 50f, 10f, 0.2f, 0.5f));
        }

        bool[] casts = [true, true, true, true, true];
        Span<int> baseTile = stackalloc int[lights.Count];

        List<LocalShadowTile> tiles = ShadowMath.AllocateLocalShadowTiles(lights, casts, lights.Count, atlasSize: 1024, tileSize: 256, baseTile, maxLights: 3);

        // The closest three have tiles, the others none.
        Assert.Equal(3, tiles.Count);
        Assert.Equal([0, 1, 2, -1, -1], baseTile.ToArray());
        Assert.Empty(ShadowMath.AllocateLocalShadowTiles(lights, casts, lights.Count, atlasSize: 1024, tileSize: 256, baseTile, maxLights: 0));
    }

    [Fact]
    public void DirectionalCascadeUsesNearestHalfTexelSnapAndProvidesHeadroomAboveSceneMaxLightZ()
    {
        var camera = new Camera { Position = new Double3(1.23, 2.0, 4.56), Yaw = 0.2f, Pitch = -0.3f };
        Vector3 toSun = Vector3.Normalize(new Vector3(0.4f, 0.9f, 0.2f));
        const float sceneMaxLightZ = 50f;
        CascadeData cascade = ShadowMath.ComputeDirectionalCascade(camera, 16f / 9f, toSun, 0.1f, 100f, 128, sceneMaxLightZ);

        // At resolution 128 over 0.1..100m, texelSize > 1.0m, so sceneMaxLightZ + 1f is insufficient for normal bias.
        Assert.True(cascade.ZMax >= sceneMaxLightZ + 2f, $"ZMax {cascade.ZMax} lacks bias headroom above {sceneMaxLightZ}");

        float centerLsX = (cascade.Left + cascade.Right) * 0.5f;
        float centerLsY = (cascade.Bottom + cascade.Top) * 0.5f;
        (float zc, _) = ShadowMath.ComputeSliceBoundingSphere(camera.VerticalFov, 16f / 9f, 0.1f, 100f);
        Vector3 rawLs = Vector3.Transform(camera.Forward * zc, cascade.LightView);
        Assert.True(MathF.Abs(centerLsX - rawLs.X) <= (cascade.WorldTexelSize * 0.501f));
        Assert.True(MathF.Abs(centerLsY - rawLs.Y) <= (cascade.WorldTexelSize * 0.501f));
    }
}
