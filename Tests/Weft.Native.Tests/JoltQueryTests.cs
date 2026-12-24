using System;
using Weft.Native.Jolt;
using Xunit;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Native.Tests;

/// <summary>What the queries of our C API (<c>aj_raycast_all</c>, <c>aj_cast_shape</c>) decide themselves: a cast that starts inside a body, and the back faces of a mesh. Order, filters and every shape are tested through the engine, in <c>Weft.Physics.Tests</c>.</summary>
public unsafe partial class JoltSmokeTests
{
    private static readonly AjQuat s_identity = new() { W = 1 };

    private static AjQueryFilter Filter(uint flags = 0) => new() { Mask = (uint)JoltApi.LayerBits, Flags = flags };

    [Fact]
    public void ACastThatStartsInsideReportsFractionZeroWithADepth()
    {
        var desc = new AjBodyDesc { Shape = Box(0.5f, 0.5f, 0.5f), Position = At(0, 0, 0), Rotation = s_identity, Motion = AjMotionType.Static, Layers = 1, Mask = (uint)JoltApi.LayerBits };
        Assert.NotEqual(NoBody, JoltApi.BodyCreate(_world, &desc));
        AjQueryFilter filter = Filter();
        AjQueryHit hit;

        Assert.True(JoltApi.CastShape(_world, Sphere(0.5f), At(0.6, 0, 0), s_identity, new AjVec3 { Y = 5 }, &filter, &hit));
        Assert.Equal(0f, hit.Fraction, 1e-4f);
        Assert.True(hit.Penetration > 0.1f);

        // A box that starts overlapping the right face and moves into the body: the real contact, 0.35 deep, pushed back out along +X.
        Assert.True(JoltApi.CastShape(_world, Box(0.25f, 0.25f, 0.25f), At(0.4, 0, 0), s_identity, new AjVec3 { X = -5 }, &filter, &hit));
        Assert.Equal(0f, hit.Fraction, 1e-4f);
        Assert.Equal(0.35f, hit.Penetration, 1e-2f);
        Assert.Equal(1f, hit.Normal.X, 1e-2f);
    }

    [Fact]
    public void TheBackOfAMeshIsHitOnlyWhenAskedFor()
    {
        // One triangle facing up (+Y).
        var vertices = stackalloc AjVec3[3];
        vertices[0] = new AjVec3 { X = -2, Z = -2 };
        vertices[1] = new AjVec3 { X = -2, Z = 2 };
        vertices[2] = new AjVec3 { X = 2, Z = 0 };
        var indices = stackalloc uint[3] { 0, 1, 2 };
        var desc = new AjBodyDesc { Shape = Own(JoltApi.ShapeMesh(vertices, 3, indices, 1)), Position = At(0, 0, 0), Rotation = s_identity, Motion = AjMotionType.Static, Layers = 1, Mask = (uint)JoltApi.LayerBits };
        Assert.NotEqual(NoBody, JoltApi.BodyCreate(_world, &desc));
        var hits = stackalloc AjQueryHit[4];

        // From above, the front: always hit.
        AjQueryFilter plain = Filter();
        AjQueryFilter back = Filter(flags: (uint)JoltApi.QueryBackFaces);
        Assert.Equal(1u, JoltApi.RaycastAll(_world, At(-1, 3, 0), new AjVec3 { Y = -6 }, &plain, hits, 4));

        // From below, the back: the way aj_raycast has it, only with the flag.
        AjRayHit single;
        Assert.True(JoltApi.Raycast(_world, At(-1, -3, 0), new AjVec3 { Y = 6 }, (uint)JoltApi.LayerBits, NoBody, &single));
        Assert.Equal(0u, JoltApi.RaycastAll(_world, At(-1, -3, 0), new AjVec3 { Y = 6 }, &plain, hits, 4));
        Assert.Equal(1u, JoltApi.RaycastAll(_world, At(-1, -3, 0), new AjVec3 { Y = 6 }, &back, hits, 4));
        Assert.Equal(single.Fraction, hits[0].Fraction, 1e-5f);

        AjQueryHit hit;
        Assert.False(JoltApi.CastShape(_world, Sphere(0.2f), At(-1, -3, 0), s_identity, new AjVec3 { Y = 6 }, &plain, &hit));
        Assert.True(JoltApi.CastShape(_world, Sphere(0.2f), At(-1, -3, 0), s_identity, new AjVec3 { Y = 6 }, &back, &hit));
    }
}
