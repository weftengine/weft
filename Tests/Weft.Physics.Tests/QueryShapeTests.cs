using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>The queries with shapes: every hit along a ray, sweeps of any shape and of an entity's own, overlaps with contact data, the closest point of a body and the bodies at a point.</summary>
public class QueryShapeTests : PhysicsFixture
{
    private static readonly Quaternion s_none = Quaternion.Identity;

    private Entity StaticBox(Double3 position, float half = 0.5f) => AddBox(position, new Vector3(half), motion: MotionKind.Static);

    [Fact]
    public void RaycastAllGivesEverySurfaceNearestFirstAndSaysWhenTheListWasCut()
    {
        Entity far = StaticBox(new Double3(8, 0.5, 0));
        Entity near = StaticBox(new Double3(2, 0.5, 0));
        Entity middle = StaticBox(new Double3(5, 0.5, 0));
        var hits = new List<PhysicsHit>();

        int total = Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 20, hits);

        Assert.Equal(3, total);
        Assert.Equal(new[] { near, middle, far }, hits.Select(h => h.Entity));
        Assert.Equal(1.5f, hits[0].Distance, 1e-3f);
        Assert.Equal(4.5f, hits[1].Distance, 1e-3f);
        Assert.Equal(7.5f / 20, hits[2].Fraction, 1e-4f);
        Assert.Equal(1.5, hits[0].Point.X, 1e-3);
        Assert.Equal(-1f, hits[0].Normal.X, 1e-3f);

        // A limit keeps the nearest ones, and the count still says how many there were.
        total = Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 20, hits, new QueryOptions(Limit: 2));
        Assert.Equal(3, total);
        Assert.Equal(new[] { near, middle }, hits.Select(h => h.Entity));

        // The array form, a ray that is too short, and no direction.
        Assert.Equal(3, Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 20).Length);
        Assert.Equal(1, Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 3, hits));
        Assert.Equal(0, Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.Zero, 3, hits));
        Assert.Empty(hits);
    }

    [Fact]
    public void TheMaskTheIgnoreListAndTheTriggersOptionFilterEveryQuery()
    {
        Entity a = Spawn(new Double3(2, 0.5, 0));
        Physics.AddBody(a, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Motion = MotionKind.Static, Layers = 1 << 1 });
        Entity b = Spawn(new Double3(5, 0.5, 0));
        Physics.AddBody(b, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Motion = MotionKind.Static, Layers = 1 << 2 });
        Entity zone = Spawn(new Double3(8, 0.5, 0));
        Physics.AddBody(zone, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Motion = MotionKind.Static, IsSensor = true });
        var origin = new Double3(0, 0.5, 0);

        Assert.Equal(new[] { a, b }, Physics.RaycastAll(origin, Vector3.UnitX, 20).Select(h => h.Entity));
        Assert.Equal(new[] { a, b, zone }, Physics.RaycastAll(origin, Vector3.UnitX, 20, new QueryOptions(Triggers: true)).Select(h => h.Entity));
        Assert.Equal(new[] { b }, Physics.RaycastAll(origin, Vector3.UnitX, 20, new QueryOptions(Mask: 1 << 2)).Select(h => h.Entity));
        Assert.Equal(new[] { b }, Physics.RaycastAll(origin, Vector3.UnitX, 20, new QueryOptions(Ignore: [a])).Select(h => h.Entity));
        Assert.Empty(Physics.RaycastAll(origin, Vector3.UnitX, 20, new QueryOptions(Ignore: [a, b])));

        Assert.True(Physics.CastBox(origin, s_none, new Vector3(0.1f), Vector3.UnitX, 20, out PhysicsHit hit));
        Assert.Equal(a, hit.Entity);
        Assert.True(Physics.CastBox(origin, s_none, new Vector3(0.1f), Vector3.UnitX, 20, out hit, new QueryOptions(Ignore: [a])));
        Assert.Equal(b, hit.Entity);
        Assert.False(Physics.CastBox(origin, s_none, new Vector3(0.1f), Vector3.UnitX, 20, out _, new QueryOptions(Mask: 1 << 5)));

        Assert.Empty(Physics.EntitiesAt(new Double3(8, 0.5, 0)));
        Assert.Equal(new[] { zone }, Physics.EntitiesAt(new Double3(8, 0.5, 0), new QueryOptions(Triggers: true)));
        Assert.Empty(Physics.OverlapShape(PhysicsShape.Sphere(0.2f), new Double3(8, 0.5, 0), s_none));
        Assert.Single(Physics.OverlapShape(PhysicsShape.Sphere(0.2f), new Double3(8, 0.5, 0), s_none, new QueryOptions(Triggers: true)));
    }

    [Fact]
    public void ABoxACapsuleAndACylinderHitTheFaceTheyMeetAtTheExpectedDistance()
    {
        Entity wall = StaticBox(new Double3(2, 0.5, 0)); // its face at x = 1.5
        var from = new Double3(-2, 0.5, 0);

        Assert.True(Physics.CastBox(from, s_none, new Vector3(0.25f), Vector3.UnitX, 10, out PhysicsHit box));
        Assert.Equal(wall, box.Entity);
        Assert.Equal(3.25f, box.Distance, 1e-3f);
        Assert.Equal(0.325f, box.Fraction, 1e-4f);
        Assert.Equal(-1f, box.Normal.X, 1e-3f);
        Assert.Equal(1.5, box.Point.X, 1e-3);

        // A capsule of radius 0.25 and height 1 (end to end), and a cylinder of the same size: their round side meets the face.
        Assert.True(Physics.CastCapsule(from, s_none, 0.25f, 1, Vector3.UnitX, 10, out PhysicsHit capsule));
        Assert.Equal(3.25f, capsule.Distance, 1e-3f);
        Assert.True(Physics.CastCylinder(from, s_none, 0.25f, 1, Vector3.UnitX, 10, out PhysicsHit cylinder));
        Assert.Equal(3.25f, cylinder.Distance, 1e-3f);

        // Lying down (a quarter turn about Z) the capsule meets the face with its cap: its center stops 0.5 from the face (1.0, 3 along from x = -2).
        Quaternion lying = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        Assert.True(Physics.CastCapsule(from, lying, 0.25f, 1, Vector3.UnitX, 10, out PhysicsHit lyingHit));
        Assert.Equal(3f, lyingHit.Distance, 1e-3f);

        // Any PhysicsShape works, and so does a direction that is not a unit vector.
        Assert.True(Physics.CastShape(PhysicsShape.Sphere(0.5f), from, s_none, new Vector3(5, 0, 0), 10, out PhysicsHit sphere));
        Assert.Equal(3f, sphere.Distance, 1e-3f);

        // A ground check: a capsule a little above the ground, cast down.
        AddGround();
        Assert.True(Physics.CastCapsule(new Double3(10, 1, 10), s_none, 0.3f, 1.8f, -Vector3.UnitY, 1, out PhysicsHit ground));
        Assert.Equal(0.1f, ground.Distance, 1e-3f); // its feet were at 0.1
        Assert.Equal(1f, ground.Normal.Y, 1e-3f);
        Assert.False(Physics.CastCapsule(new Double3(10, 1.5, 10), s_none, 0.3f, 1.8f, -Vector3.UnitY, 0.3f, out _));

        // Aimed away, nothing; and a shape that overlaps already is hit at once.
        Assert.False(Physics.CastBox(from, s_none, new Vector3(0.25f), -Vector3.UnitX, 10, out _));
        Assert.True(Physics.CastBox(new Double3(1.4, 0.5, 0), s_none, new Vector3(0.25f), Vector3.UnitX, 10, out PhysicsHit inside));
        Assert.Equal(0f, inside.Distance);
        Assert.Equal(0.15f, inside.Penetration, 1e-2f);
        Assert.Equal(-1f, inside.Normal.X, 1e-2f);
    }

    [Fact]
    public void CastShapeAllGivesOneHitForEachBodyNearestFirst()
    {
        Entity far = StaticBox(new Double3(8, 0.5, 0));
        Entity near = StaticBox(new Double3(2, 0.5, 0));
        var hits = new List<PhysicsHit>();

        int total = Physics.CastBoxAll(new Double3(0, 0.5, 0), s_none, new Vector3(0.25f), Vector3.UnitX, 20, hits);

        Assert.Equal(2, total);
        Assert.Equal(new[] { near, far }, hits.Select(h => h.Entity));
        Assert.Equal(1.25f, hits[0].Distance, 1e-3f);
        Assert.Equal(7.25f, hits[1].Distance, 1e-3f);
        Assert.Equal(2, Physics.CastShapeAll(PhysicsShape.Sphere(0.25f), new Double3(0, 0.5, 0), s_none, Vector3.UnitX, 20).Length);
        Assert.Equal(2, Physics.CastCapsuleAll(new Double3(0, 0.5, 0), s_none, 0.25f, 1, Vector3.UnitX, 20, hits, new QueryOptions(Limit: 1)));
        Assert.Single(hits);
        Assert.Equal(near, hits[0].Entity);
    }

    [Fact]
    public void CastColliderSweepsAnEntitysOwnShapeAndPassesThroughItself()
    {
        AddGround();
        Entity crate = AddBox(new Double3(0, 3, 0));
        Entity wall = StaticBox(new Double3(5, 3, 0), 0.5f);
        Run(0.25); // it falls: the pose is not where it began
        (Double3 pose, Quaternion turn) = Physics.Pose(crate);
        var hits = new List<PhysicsHit>();

        // Down: the ground, at the distance its own bottom is above it (not itself at distance 0).
        Assert.True(Physics.CastCollider(crate, -Vector3.UnitY, 10, out PhysicsHit down));
        Assert.NotEqual(crate, down.Entity);
        Assert.Equal((float)(pose.Y - 0.5), down.Distance, 1e-3f);

        // A cast from another pose: where it would stand.
        Assert.True(Physics.CastCollider(crate, new Double3(0, 3, 0), turn, Vector3.UnitX, 10, out PhysicsHit side));
        Assert.Equal(wall, side.Entity);
        Assert.Equal(4f, side.Distance, 1e-3f);

        Assert.Equal(1, Physics.CastColliderAll(crate, new Double3(0, 3, 0), turn, Vector3.UnitX, 10, hits));
        Entity bare = Spawn(new Double3(0, 0, 0));
        Assert.Throws<ValueException>(() =>
        {
            _ = Physics.CastCollider(bare, Vector3.UnitX, 1, out _);
        });
    }

    [Fact]
    public void ACapsuleOverlappingTwoBodiesGivesBothWithContactData()
    {
        Entity deep = StaticBox(new Double3(0, 0.5, 0), 0.25f);
        Entity shallow = StaticBox(new Double3(0.9, 0.5, 0), 0.25f);
        StaticBox(new Double3(5, 0.5, 0), 0.25f);
        var hits = new List<PhysicsHit>();

        int total = Physics.OverlapCapsule(new Double3(0.3, 0.5, 0), s_none, 0.5f, 2, hits);

        Assert.Equal(2, total);
        Assert.Equal(new[] { deep, shallow }, hits.Select(h => h.Entity));
        Assert.True(hits[0].Penetration > hits[1].Penetration);
        Assert.True(hits[1].Penetration > 0.01f);
        Assert.True(hits[0].Normal.X > 0.9f);
        Assert.True(hits[1].Normal.X < -0.9f);
        Assert.Equal(0, hits[0].Distance);

        Assert.Equal(2, Physics.OverlapCylinder(new Double3(0.3, 0.5, 0), s_none, 0.5f, 1, hits));
        Assert.Equal(0, Physics.OverlapCapsule(new Double3(3, 0.5, 0), s_none, 0.2f, 1, hits));
        Assert.Single(Physics.OverlapShape(PhysicsShape.Sphere(0.3f), new Double3(1.2, 0.5, 0), s_none));
    }

    [Fact]
    public void OverlapColliderFindsWhatIsInTheWayAtAPoseAndNotItself()
    {
        Entity crate = AddBox(new Double3(0, 5, 0), motion: MotionKind.Kinematic);
        Entity block = StaticBox(new Double3(0.8, 5, 0));
        var hits = new List<PhysicsHit>();

        Assert.Equal(1, Physics.OverlapCollider(crate, hits));
        Assert.Equal(block, hits[0].Entity);
        Assert.Equal(0, Physics.OverlapCollider(crate, new Double3(0, 5, 3), s_none, hits));
        Assert.Equal(1, Physics.OverlapCollider(crate, new Double3(0, 5, 0.5), s_none, hits));
    }

    [Fact]
    public void ClosestPointOfABoxASphereAndAPointInside()
    {
        Entity box = StaticBox(new Double3(0, 1, 0), 1);
        Entity ball = Spawn(new Double3(0, 10, 0));
        Physics.AddBody(ball, new BodyDesc { Shape = PhysicsShape.Sphere(1), Motion = MotionKind.Static });

        Assert.True(Physics.ClosestPoint(box, new Double3(3, 1.5, 0), 10, out PhysicsClosestPoint onBox));
        Assert.Equal(1, onBox.Point.X, 1e-3);
        Assert.Equal(1.5, onBox.Point.Y, 1e-3);
        Assert.Equal(2f, onBox.Distance, 1e-3f);
        Assert.Equal(1f, onBox.Normal.X, 1e-3f);
        Assert.False(onBox.Inside);

        Assert.True(Physics.ClosestPoint(ball, new Double3(0, 13, 0), out PhysicsClosestPoint onBall));
        Assert.Equal(11, onBall.Point.Y, 1e-3);
        Assert.Equal(2f, onBall.Distance, 1e-3f);

        Assert.False(Physics.ClosestPoint(ball, new Double3(0, 13, 0), 1.5f, out _));

        Assert.True(Physics.ClosestPoint(box, new Double3(0.8, 1.1, 0), 5, out PhysicsClosestPoint inside));
        Assert.True(inside.Inside);
        Assert.Equal(0f, inside.Distance);
        Assert.Equal(1, inside.Point.X, 1e-2);
    }

    [Fact]
    public void EntitiesAtFindsTheBodiesThatContainAPoint()
    {
        Entity a = StaticBox(new Double3(0, 1, 0), 1);
        Entity b = StaticBox(new Double3(0.5, 1, 0), 1);
        StaticBox(new Double3(10, 1, 0));
        var found = new List<Entity>();

        Assert.Equal(2, Physics.EntitiesAt(new Double3(0.7, 1, 0), found));
        Assert.Equal(new[] { a.Id, b.Id }.Order(), found.Select(e => e.Id).Order());
        Assert.Equal(new[] { a }, Physics.EntitiesAt(new Double3(-0.8, 1, 0)));
        Assert.Empty(Physics.EntitiesAt(new Double3(5, 1, 0)));
        Assert.Equal(2, Physics.EntitiesAt(new Double3(0.7, 1, 0), found, new QueryOptions(Limit: 1)));
        Assert.Single(found);
    }

    [Fact]
    public void ResultsFarFromTheOriginAreTheSameOffset()
    {
        const double Far = 1.0e6;
        Entity wall = StaticBox(new Double3(Far + 2, 0.5, -Far));
        Entity other = StaticBox(new Double3(Far + 6, 0.5, -Far));
        var from = new Double3(Far - 2, 0.5, -Far);
        var hits = new List<PhysicsHit>();

        Assert.Equal(2, Physics.RaycastAll(new Double3(Far, 0.5, -Far), Vector3.UnitX, 20, hits));
        Assert.Equal(Far + 1.5, hits[0].Point.X, 1e-4);
        Assert.Equal(Far + 5.5, hits[1].Point.X, 1e-4);
        Assert.Equal(1.5f, hits[0].Distance, 1e-4f);

        Assert.True(Physics.CastBox(from, s_none, new Vector3(0.25f), Vector3.UnitX, 10, out PhysicsHit cast));
        Assert.Equal(wall, cast.Entity);
        Assert.Equal(3.25f, cast.Distance, 1e-3f);
        Assert.Equal(Far + 1.5, cast.Point.X, 1e-3);

        Assert.Equal(1, Physics.OverlapCapsule(new Double3(Far + 1.8, 0.5, -Far), s_none, 0.5f, 1, hits));
        Assert.Equal(wall, hits[0].Entity);
        Assert.True(hits[0].Penetration > 0.1f);

        Assert.True(Physics.ClosestPoint(other, new Double3(Far + 3, 0.5, -Far), 10, out PhysicsClosestPoint closest));
        Assert.Equal(Far + 5.5, closest.Point.X, 1e-3);
        Assert.Equal(2.5f, closest.Distance, 1e-3f);
        Assert.Equal(new[] { wall }, Physics.EntitiesAt(new Double3(Far + 2.2, 0.5, -Far)));
    }

    [Fact]
    public void TheListFormsAllocateNothingOnceWarm()
    {
        Entity wall = StaticBox(new Double3(4, 0.5, 0));
        Entity other = StaticBox(new Double3(8, 0.5, 0));
        Entity crate = AddBox(new Double3(0, 5, 0), motion: MotionKind.Kinematic);
        var hits = new List<PhysicsHit>();
        var entities = new List<Entity>();
        Entity[] ignore = [wall];
        var options = new QueryOptions(Mask: PhysicsLayers.All, Ignore: ignore, Triggers: true);
        var from = new Double3(0, 0.5, 0);

        void Ask()
        {
            _ = Physics.RaycastAll(from, Vector3.UnitX, 20, hits, options);
            _ = Physics.CastBox(from, s_none, new Vector3(0.25f), Vector3.UnitX, 20, out _, options);
            _ = Physics.CastCapsule(from, s_none, 0.25f, 1, Vector3.UnitX, 20, out _);
            _ = Physics.CastCylinderAll(from, s_none, 0.25f, 1, Vector3.UnitX, 20, hits);
            _ = Physics.CastCollider(crate, Vector3.UnitX, 20, out _);
            _ = Physics.OverlapCapsule(new Double3(4, 0.5, 0), s_none, 0.5f, 1, hits);
            _ = Physics.OverlapCollider(crate, new Double3(4, 0.5, 0), s_none, hits);
            _ = Physics.ClosestPoint(other, from, 10, out _);
            _ = Physics.EntitiesAt(new Double3(4, 0.5, 0), entities, options);
        }

        for (int i = 0; i < 4; i++)
        {
            Ask(); // grows the lists and the native buffers, makes the cached shapes, and compiles
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            Ask();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void DebugQueriesDrawTheLastQueriesOnceAndForgetThem()
    {
        StaticBox(new Double3(4, 0.5, 0));
        var draw = new DebugDraw();

        // Off: nothing is kept.
        _ = Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 20);
        Physics.DrawQueryDebug(draw);
        Assert.True(draw.IsEmpty);

        Physics.DebugQueries = true;
        _ = Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 20);
        Physics.DrawQueryDebug(draw);
        int ray = draw.LineCount;
        Assert.True(ray > 1); // the ray, and the red mark and the arrow of its hit
        draw.Clear();
        Physics.DrawQueryDebug(draw);
        Assert.True(draw.IsEmpty); // drawn once

        // A sweep draws the shape at both ends; an overlap, the shape; the other queries, a mark.
        _ = Physics.CastBox(new Double3(0, 0.5, 0), s_none, new Vector3(0.25f), Vector3.UnitX, 20, out _);
        Physics.DrawQueryDebug(draw);
        Assert.True(draw.LineCount > 2 * 12);
        draw.Clear();
        _ = Physics.OverlapCapsule(new Double3(4, 0.5, 0), s_none, 0.5f, 1, new List<PhysicsHit>());
        _ = Physics.EntitiesAt(new Double3(4, 0.5, 0));
        Physics.DrawQueryDebug(draw);
        Assert.True(draw.LineCount > 3);

        // Only the last 64 are kept.
        draw.Clear();
        for (int i = 0; i < 200; i++)
        {
            _ = Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 20);
        }

        Physics.DrawQueryDebug(draw);
        Assert.Equal(64 * ray, draw.LineCount);

        // Off again: dropped.
        _ = Physics.RaycastAll(new Double3(0, 0.5, 0), Vector3.UnitX, 20);
        Physics.DebugQueries = false;
        draw.Clear();
        Physics.DrawQueryDebug(draw);
        Assert.True(draw.IsEmpty);
    }
}
