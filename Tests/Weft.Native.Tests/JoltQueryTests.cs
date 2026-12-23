using System;
using Weft.Native.Jolt;
using Xunit;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Native.Tests;

/// <summary>The full form of the queries of our C API (<c>aj_raycast_all</c>, <c>aj_cast_shape</c>, <c>aj_overlap_shape</c>, <c>aj_closest_point</c>, <c>aj_collide_point</c>): every hit in order, any shape, contact data, filters.</summary>
public unsafe partial class JoltSmokeTests
{
    private static readonly AjQuat s_identity = new() { W = 1 };

    // A static box of these half extents (a flat face is what the casts below hit), on layer `layer`, as a sensor when asked.
    private uint StaticBox(double x, double y, double z, float half = 0.5f, int layer = 0, bool sensor = false)
    {
        var desc = new AjBodyDesc
        {
            Shape = Box(half, half, half),
            Position = At(x, y, z),
            Rotation = s_identity,
            Motion = AjMotionType.Static,
            Layers = 1u << layer,
            Mask = (uint)JoltApi.LayerBits,
            Sensor = sensor,
            AllowSleeping = true,
        };
        uint id = JoltApi.BodyCreate(_world, &desc);
        Assert.NotEqual(NoBody, id);
        return id;
    }

    private static AjQueryFilter Filter(uint mask = (uint)0x3FFF, uint flags = 0, uint[]? ignore = null, uint* ignoreStorage = null)
    {
        var filter = new AjQueryFilter { Mask = mask, Flags = flags };
        if (ignore is { Length: > 0 })
        {
            for (int i = 0; i < ignore.Length; i++)
            {
                ignoreStorage[i] = ignore[i];
            }

            filter.Ignore = ignoreStorage;
            filter.IgnoreCount = (uint)ignore.Length;
        }

        return filter;
    }

    [Fact]
    public void ARayThroughThreeBoxesGivesThreeHitsInOrderAndTheCountBeyondTheCapacity()
    {
        uint far = StaticBox(8, 0, 0);
        uint near = StaticBox(2, 0, 0);
        uint middle = StaticBox(5, 0, 0);
        AjQueryFilter filter = Filter();
        var hits = stackalloc AjQueryHit[8];

        uint total = JoltApi.RaycastAll(_world, At(0, 0, 0), new AjVec3 { X = 20 }, &filter, hits, 8);

        Assert.Equal(3u, total);
        Assert.Equal(near, hits[0].Body);
        Assert.Equal(middle, hits[1].Body);
        Assert.Equal(far, hits[2].Body);
        Assert.Equal(1.5f / 20, hits[0].Fraction, 1e-4f);
        Assert.Equal(4.5f / 20, hits[1].Fraction, 1e-4f);
        Assert.Equal(7.5f / 20, hits[2].Fraction, 1e-4f);
        Assert.Equal(1.5, hits[0].Point.X, 1e-4);
        Assert.Equal(-1f, hits[0].Normal.X, 1e-4f);

        // Room for two: the nearest two are written, and the total says that there were more.
        var two = stackalloc AjQueryHit[2];
        Assert.Equal(3u, JoltApi.RaycastAll(_world, At(0, 0, 0), new AjVec3 { X = 20 }, &filter, two, 2));
        Assert.Equal(near, two[0].Body);
        Assert.Equal(middle, two[1].Body);

        // Too short a ray reaches only the first; no room at all still counts.
        Assert.Equal(1u, JoltApi.RaycastAll(_world, At(0, 0, 0), new AjVec3 { X = 3 }, &filter, hits, 8));
        Assert.Equal(3u, JoltApi.RaycastAll(_world, At(0, 0, 0), new AjVec3 { X = 20 }, &filter, null, 0));

        // A null filter is every layer and nothing ignored, and the first hit is the one aj_raycast finds.
        Assert.Equal(3u, JoltApi.RaycastAll(_world, At(0, 0, 0), new AjVec3 { X = 20 }, null, hits, 8));
        AjRayHit single;
        Assert.True(JoltApi.Raycast(_world, At(0, 0, 0), new AjVec3 { X = 20 }, (uint)JoltApi.LayerBits, NoBody, &single));
        Assert.Equal(single.Body, hits[0].Body);
        Assert.Equal(single.Fraction, hits[0].Fraction, 1e-5f);
    }

    [Fact]
    public void TheMaskTheIgnoreListAndTheTriggersFlagFilterTheHits()
    {
        uint a = StaticBox(2, 0, 0, layer: 1);
        uint b = StaticBox(5, 0, 0, layer: 2);
        uint c = StaticBox(8, 0, 0, layer: 1);
        uint sensor = StaticBox(11, 0, 0, layer: 1, sensor: true);
        var hits = stackalloc AjQueryHit[8];
        var ignored = stackalloc uint[4];
        var direction = new AjVec3 { X = 20 };

        // Triggers are not hit unless asked for.
        AjQueryFilter all = Filter();
        Assert.Equal(3u, JoltApi.RaycastAll(_world, At(0, 0, 0), direction, &all, hits, 8));
        AjQueryFilter withTriggers = Filter(flags: (uint)JoltApi.QueryTriggers);
        Assert.Equal(4u, JoltApi.RaycastAll(_world, At(0, 0, 0), direction, &withTriggers, hits, 8));
        Assert.Equal(sensor, hits[3].Body);

        // The mask picks layers.
        AjQueryFilter layer1 = Filter(1u << 1);
        Assert.Equal(2u, JoltApi.RaycastAll(_world, At(0, 0, 0), direction, &layer1, hits, 8));
        Assert.Equal(a, hits[0].Body);
        Assert.Equal(c, hits[1].Body);
        AjQueryFilter layer2 = Filter(1u << 2);
        Assert.Equal(1u, JoltApi.RaycastAll(_world, At(0, 0, 0), direction, &layer2, hits, 8));
        Assert.Equal(b, hits[0].Body);
        AjQueryFilter none = Filter(1u << 5);
        Assert.Equal(0u, JoltApi.RaycastAll(_world, At(0, 0, 0), direction, &none, hits, 8));

        // Several bodies can be ignored.
        AjQueryFilter skip = Filter(ignore: [a, c], ignoreStorage: ignored);
        Assert.Equal(1u, JoltApi.RaycastAll(_world, At(0, 0, 0), direction, &skip, hits, 8));
        Assert.Equal(b, hits[0].Body);

        // The same filter works for the other queries.
        AjShape* ball = Sphere(0.25f);
        AjQueryHit hit;
        Assert.True(JoltApi.CastShape(_world, ball, At(0, 0, 0), s_identity, direction, &all, &hit));
        Assert.Equal(a, hit.Body);
        Assert.True(JoltApi.CastShape(_world, ball, At(0, 0, 0), s_identity, direction, &skip, &hit));
        Assert.Equal(b, hit.Body);
        Assert.False(JoltApi.CastShape(_world, ball, At(0, 0, 0), s_identity, direction, &none, &hit));
        Assert.Equal(0u, JoltApi.OverlapShape(_world, ball, At(11, 0, 0), s_identity, &all, hits, 8));
        Assert.Equal(1u, JoltApi.OverlapShape(_world, ball, At(11, 0, 0), s_identity, &withTriggers, hits, 8));
        var ids = stackalloc uint[4];
        Assert.Equal(0u, JoltApi.CollidePoint(_world, At(11, 0, 0), &all, ids, 4));
        Assert.Equal(1u, JoltApi.CollidePoint(_world, At(11, 0, 0), &withTriggers, ids, 4));
        Assert.Equal(sensor, ids[0]);
    }

    [Fact]
    public void ABoxACapsuleAndACylinderHitTheFaceTheyMeetAtTheExpectedFraction()
    {
        uint wall = StaticBox(2, 0, 0); // its face at x = 1.5
        AjQueryFilter filter = Filter();
        var direction = new AjVec3 { X = 10 };
        AjQueryHit hit;

        // A box of half 0.25 from x = -2: its leading face meets the wall's when its center is at 1.25, 3.25 along 10.
        Assert.True(JoltApi.CastShape(_world, Box(0.25f, 0.25f, 0.25f), At(-2, 0, 0), s_identity, direction, &filter, &hit));
        Assert.Equal(wall, hit.Body);
        Assert.Equal(3.25f / 10, hit.Fraction, 1e-3f);
        Assert.Equal(-1f, hit.Normal.X, 1e-3f);
        Assert.Equal(1.5, hit.Point.X, 1e-3);
        Assert.Equal(0f, hit.Penetration, 1e-3f);

        // A capsule (half height 0.5, radius 0.25) standing up and a cylinder (half height 0.5, radius 0.25) do the same, their round side against the face.
        Assert.True(JoltApi.CastShape(_world, Own(JoltApi.ShapeCapsule(0.5f, 0.25f)), At(-2, 0, 0), s_identity, direction, &filter, &hit));
        Assert.Equal(3.25f / 10, hit.Fraction, 1e-3f);
        Assert.Equal(-1f, hit.Normal.X, 1e-3f);
        Assert.True(JoltApi.CastShape(_world, Own(JoltApi.ShapeCylinder(0.5f, 0.25f)), At(-2, 0, 0), s_identity, direction, &filter, &hit));
        Assert.Equal(3.25f / 10, hit.Fraction, 1e-3f);
        Assert.Equal(-1f, hit.Normal.X, 1e-3f);

        // Turned a quarter around Z, the capsule lies along X and meets the face with its cap: the center stops at 1.5 - (0.5 + 0.25) = 0.75.
        float half = MathF.Sqrt(0.5f);
        Assert.True(JoltApi.CastShape(_world, Own(JoltApi.ShapeCapsule(0.5f, 0.25f)), At(-2, 0, 0), new AjQuat { Z = half, W = half }, direction, &filter, &hit));
        Assert.Equal(2.75f / 10, hit.Fraction, 1e-3f);

        // Aimed away, or too short, nothing is hit.
        Assert.False(JoltApi.CastShape(_world, Box(0.25f, 0.25f, 0.25f), At(-2, 0, 0), s_identity, new AjVec3 { X = -10 }, &filter, &hit));
        Assert.False(JoltApi.CastShape(_world, Box(0.25f, 0.25f, 0.25f), At(-2, 0, 0), s_identity, new AjVec3 { X = 2 }, &filter, &hit));
    }

    [Fact]
    public void ACastThatStartsInsideReportsFractionZeroWithADepth()
    {
        StaticBox(0, 0, 0);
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
    public void ACastAllGivesTheNearestHitOfEachBodyNearestFirstAndTheCountBeyondTheCapacity()
    {
        uint far = StaticBox(8, 0, 0);
        uint near = StaticBox(2, 0, 0);
        uint middle = StaticBox(5, 0, 0);
        AjQueryFilter filter = Filter();
        var hits = stackalloc AjQueryHit[8];
        AjShape* ball = Sphere(0.25f);

        uint total = JoltApi.CastShapeAll(_world, ball, At(0, 0, 0), s_identity, new AjVec3 { X = 20 }, &filter, hits, 8);

        Assert.Equal(3u, total);
        Assert.Equal(near, hits[0].Body);
        Assert.Equal(middle, hits[1].Body);
        Assert.Equal(far, hits[2].Body);
        Assert.Equal(1.25f / 20, hits[0].Fraction, 1e-3f);
        Assert.Equal(4.25f / 20, hits[1].Fraction, 1e-3f);
        Assert.Equal(7.25f / 20, hits[2].Fraction, 1e-3f);

        var one = stackalloc AjQueryHit[1];
        Assert.Equal(3u, JoltApi.CastShapeAll(_world, ball, At(0, 0, 0), s_identity, new AjVec3 { X = 20 }, &filter, one, 1));
        Assert.Equal(near, one[0].Body);
    }

    [Fact]
    public void ACapsuleOverlappingTwoBodiesGivesBothWithAPositivePenetrationDeepestFirst()
    {
        uint deep = StaticBox(0, 0, 0, half: 0.25f);
        uint shallow = StaticBox(0.9, 0, 0, half: 0.25f);
        StaticBox(5, 0, 0, half: 0.25f); // too far
        AjQueryFilter filter = Filter();
        var hits = stackalloc AjQueryHit[8];

        // A standing capsule of radius 0.5 centered at x = 0.3: 0.45 of it reaches into the first box, 0.1 into the second.
        uint total = JoltApi.OverlapShape(_world, Own(JoltApi.ShapeCapsule(0.5f, 0.5f)), At(0.3, 0, 0), s_identity, &filter, hits, 8);

        Assert.Equal(2u, total);
        Assert.Equal(deep, hits[0].Body);
        Assert.Equal(shallow, hits[1].Body);
        Assert.True(hits[0].Penetration > hits[1].Penetration);
        Assert.True(hits[1].Penetration > 0.01f);
        Assert.Equal(0.25f - 0.3f + 0.5f, hits[0].Penetration, 0.02f);

        // Each normal points out of the body hit, toward the capsule.
        Assert.True(hits[0].Normal.X > 0.9f);
        Assert.True(hits[1].Normal.X < -0.9f);
        Assert.Equal(0.25, hits[0].Point.X, 0.02);

        Assert.Equal(0u, JoltApi.OverlapShape(_world, Sphere(0.1f), At(3, 0, 0), s_identity, &filter, hits, 8));
        Assert.Equal(2u, JoltApi.OverlapShape(_world, Own(JoltApi.ShapeCapsule(0.5f, 0.5f)), At(0.3, 0, 0), s_identity, &filter, null, 0));
    }

    [Fact]
    public void ClosestPointFindsTheNearestSurfacePointOfABoxAndASphere()
    {
        var boxDesc = new AjBodyDesc { Shape = Box(1, 1, 1), Position = At(0, 0, 0), Rotation = s_identity, Motion = AjMotionType.Static, Layers = 1, Mask = (uint)JoltApi.LayerBits };
        uint box = JoltApi.BodyCreate(_world, &boxDesc);
        var ballDesc = new AjBodyDesc { Shape = Sphere(1), Position = At(0, 10, 0), Rotation = s_identity, Motion = AjMotionType.Static, Layers = 1, Mask = (uint)JoltApi.LayerBits };
        uint ball = JoltApi.BodyCreate(_world, &ballDesc);
        AjClosestPoint result;

        Assert.True(JoltApi.ClosestPoint(_world, box, At(3, 0.5, 0), 10, &result));
        Assert.Equal(1, result.Point.X, 1e-3);
        Assert.Equal(0.5, result.Point.Y, 1e-3);
        Assert.Equal(2f, result.Distance, 1e-3f);
        Assert.Equal(1f, result.Normal.X, 1e-3f);
        Assert.False(result.Inside);

        Assert.True(JoltApi.ClosestPoint(_world, ball, At(0, 13, 0), 5, &result));
        Assert.Equal(11, result.Point.Y, 1e-3);
        Assert.Equal(2f, result.Distance, 1e-3f);
        Assert.Equal(1f, result.Normal.Y, 1e-3f);

        // Out of range.
        Assert.False(JoltApi.ClosestPoint(_world, ball, At(0, 13, 0), 1.5f, &result));

        // Inside a solid body: found, with no distance, and the nearest face.
        Assert.True(JoltApi.ClosestPoint(_world, box, At(0.8, 0.1, 0), 5, &result));
        Assert.True(result.Inside);
        Assert.Equal(0f, result.Distance);
        Assert.Equal(1, result.Point.X, 1e-2);
        Assert.Equal(1f, result.Normal.X, 1e-2f);

        // A body that is not there.
        Assert.False(JoltApi.ClosestPoint(_world, NoBody, At(0, 0, 0), 5, &result));
    }

    [Fact]
    public void CollidePointFindsTheBodiesThatContainAPoint()
    {
        uint a = StaticBox(0, 0, 0, half: 1);
        uint b = StaticBox(0.5, 0, 0, half: 1); // overlaps the first
        StaticBox(10, 0, 0);
        AjQueryFilter filter = Filter();
        var ids = stackalloc uint[4];

        Assert.Equal(2u, JoltApi.CollidePoint(_world, At(0.7, 0, 0), &filter, ids, 4));
        Assert.True((ids[0] == a && ids[1] == b) || (ids[0] == b && ids[1] == a));
        Assert.Equal(1u, JoltApi.CollidePoint(_world, At(-0.8, 0, 0), &filter, ids, 4));
        Assert.Equal(a, ids[0]);
        Assert.Equal(0u, JoltApi.CollidePoint(_world, At(5, 0, 0), &filter, ids, 4));
        Assert.Equal(2u, JoltApi.CollidePoint(_world, At(0.7, 0, 0), &filter, null, 0));

        var skipStorage = stackalloc uint[1];
        AjQueryFilter skip = Filter(ignore: [a], ignoreStorage: skipStorage);
        Assert.Equal(1u, JoltApi.CollidePoint(_world, At(0.7, 0, 0), &skip, ids, 4));
        Assert.Equal(b, ids[0]);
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

    [Fact]
    public void QueriesFarFromTheOriginKeepTheirPrecision()
    {
        const double Far = 1.0e7;
        uint wall = StaticBox(Far + 2, 0, -Far);
        AjQueryFilter filter = Filter();
        var hits = stackalloc AjQueryHit[2];

        Assert.Equal(1u, JoltApi.RaycastAll(_world, At(Far, 0, -Far), new AjVec3 { X = 10 }, &filter, hits, 2));
        Assert.Equal(Far + 1.5, hits[0].Point.X, 1e-6);
        Assert.Equal(wall, hits[0].Body);

        AjQueryHit hit;
        Assert.True(JoltApi.CastShape(_world, Box(0.25f, 0.25f, 0.25f), At(Far - 2, 0, -Far), s_identity, new AjVec3 { X = 10 }, &filter, &hit));
        Assert.Equal(3.25f / 10, hit.Fraction, 1e-3f);
        Assert.Equal(Far + 1.5, hit.Point.X, 1e-3);
    }
}
