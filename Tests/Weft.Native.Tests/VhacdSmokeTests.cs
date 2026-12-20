using System;
using System.Collections.Generic;
using Weft.Native.Vhacd;
using Xunit;
using VhacdApi = Weft.Native.Vhacd.Vhacd;

namespace Weft.Native.Tests;

/// <summary>Our C API over V-HACD splits a concave mesh into convex hulls, and refuses what is not a mesh.</summary>
public unsafe class VhacdSmokeTests
{
    private static void Require() => NativeRequirements.Require(typeof(VhacdApi).Assembly, "vhacd");

    /// <summary>An L, 2 by 2 by 1 with a 1 by 1 corner cut away (a volume of 3), as a closed triangle mesh (a profile extruded along z).</summary>
    private static (float[] Vertices, uint[] Indices) LShape()
    {
        float[,] profile = { { 0, 0 }, { 2, 0 }, { 2, 1 }, { 1, 1 }, { 1, 2 }, { 0, 2 } };
        int n = profile.GetLength(0);
        var vertices = new List<float>();
        for (int layer = 0; layer < 2; layer++)
        {
            for (int i = 0; i < n; i++)
            {
                vertices.AddRange([profile[i, 0], profile[i, 1], layer]);
            }
        }

        var indices = new List<uint>();
        for (uint i = 2; i < n; i++)
        {
            indices.AddRange([0, i, i - 1]); // the bottom faces down
            indices.AddRange([(uint)n, (uint)n + i - 1, (uint)n + i]); // the top faces up
        }

        for (int i = 0; i < n; i++)
        {
            uint a = (uint)i;
            uint b = (uint)((i + 1) % n);
            indices.AddRange([a, b, (uint)n + b, a, (uint)n + b, (uint)n + a]);
        }

        return ([.. vertices], [.. indices]);
    }

    [Fact]
    public void AnLShapeBecomesSeveralHullsThatCoverItsVolume()
    {
        Require();
        (float[] vertices, uint[] indices) = LShape();
        VhSettings settings = VhacdApi.DefaultSettings();
        Assert.Equal(16u, settings.MaxHulls);
        settings.Resolution = 100000;
        VhResult* result;
        fixed (float* v = vertices)
        fixed (uint* i = indices)
        {
            result = VhacdApi.Decompose(v, (uint)(vertices.Length / 3), i, (uint)(indices.Length / 3), &settings);
        }

        Assert.True(result != null);
        try
        {
            uint hulls = VhacdApi.ResultHullCount(result);
            Assert.InRange(hulls, 2u, 16u);
            double volume = 0;
            for (uint h = 0; h < hulls; h++)
            {
                uint count = VhacdApi.HullVertexCount(result, h);
                Assert.InRange(count, 4u, 64u);
                float* points = VhacdApi.HullVertices(result, h);
                Assert.True(points != null);
                for (uint p = 0; p < count * 3; p++)
                {
                    Assert.InRange(points[p], -0.1f, 2.1f); // inside the L's box
                }

                volume += VhacdApi.HullVolume(result, h);
            }

            // The L has a volume of 3 and its convex hull of 3.5: the hulls together are close to the shape, not to its box (4).
            Assert.InRange(volume, 2.8, 3.5);
        }
        finally
        {
            VhacdApi.ResultFree(result);
        }
    }

    [Fact]
    public void TheSameMeshMakesTheSameHullsEveryTime()
    {
        Require();
        (float[] vertices, uint[] indices) = LShape();
        double Run()
        {
            VhSettings settings = VhacdApi.DefaultSettings();
            fixed (float* v = vertices)
            fixed (uint* i = indices)
            {
                VhResult* result = VhacdApi.Decompose(v, (uint)(vertices.Length / 3), i, (uint)(indices.Length / 3), &settings);
                Assert.True(result != null);
                double sum = VhacdApi.ResultHullCount(result);
                for (uint h = 0; h < VhacdApi.ResultHullCount(result); h++)
                {
                    sum = (sum * 31) + VhacdApi.HullVolume(result, h);
                }

                VhacdApi.ResultFree(result);
                return sum;
            }
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void TheConvexHullOfAnLIsItsBoxWithTheCornerFilledIn()
    {
        Require();
        (float[] vertices, _) = LShape(); // the L's own points: the hull is the box with a slanted face over the cut corner, 3.5 cubic units
        VhResult* result;
        fixed (float* v = vertices)
        {
            result = VhacdApi.ConvexHull(v, (uint)(vertices.Length / 3), 64);
        }

        Assert.True(result != null);
        try
        {
            Assert.Equal(1u, VhacdApi.ResultHullCount(result));
            Assert.InRange(VhacdApi.HullVertexCount(result, 0), 4u, 12u);
            Assert.InRange(VhacdApi.HullVolume(result, 0), 3.49, 3.51);
        }
        finally
        {
            VhacdApi.ResultFree(result);
        }

        float[] flat = [0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0];
        fixed (float* f = flat)
        {
            Assert.True(VhacdApi.ConvexHull(f, 4, 64) == null); // all in one plane
            Assert.True(VhacdApi.ConvexHull(f, 3, 64) == null);
        }
    }

    [Fact]
    public void WhatIsNotAMeshIsRefused()
    {
        Require();
        (float[] vertices, uint[] indices) = LShape();
        VhSettings settings = VhacdApi.DefaultSettings();
        fixed (float* v = vertices)
        fixed (uint* i = indices)
        {
            Assert.True(VhacdApi.Decompose(null, 8, i, 4, &settings) == null);
            Assert.True(VhacdApi.Decompose(v, 3, i, 4, &settings) == null); // fewer than four vertices
            Assert.True(VhacdApi.Decompose(v, (uint)(vertices.Length / 3), i, 0, &settings) == null); // no triangles
            Assert.True(VhacdApi.Decompose(v, 4, i, 4, &settings) == null); // an index past the vertices
            settings.MaxHulls = 0;
            Assert.True(VhacdApi.Decompose(v, (uint)(vertices.Length / 3), i, (uint)(indices.Length / 3), &settings) == null);
            settings = VhacdApi.DefaultSettings();
            vertices[4] = float.NaN;
            Assert.True(VhacdApi.Decompose(v, (uint)(vertices.Length / 3), i, (uint)(indices.Length / 3), &settings) == null);
        }

        Assert.Equal(0u, VhacdApi.ResultHullCount(null));
        VhacdApi.ResultFree(null); // nothing to free
    }
}
