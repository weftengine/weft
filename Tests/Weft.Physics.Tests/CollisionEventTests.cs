using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>The events of authored bodies: who asks for them, in what order they come, and what they say when a body or an entity goes.</summary>
public class CollisionEventTests : PhysicsFixture
{
    private Entity Crate(Double3 position, Rigidbody? body = null, Entity parent = default)
    {
        Entity entity = Spawn(position, parent: parent);
        Ecs.Set(entity, new Collider { Size = Vector3.One });
        Ecs.Set(entity, body ?? new Rigidbody());
        return entity;
    }

    private Entity Ground()
    {
        Entity ground = Spawn(new Double3(0, -1, 0));
        Ecs.Set(ground, new Collider { Size = new Vector3(100, 2, 100) });
        return ground;
    }

    [Fact]
    public void ABodyThatNobodyListensToReportsNoCollisionAndATriggerAlwaysReports()
    {
        _ = Ground();
        Entity box = Crate(new Double3(0, 3, 0));
        Entity zone = Spawn(new Double3(0, 1.5, 0));
        Ecs.Set(zone, new Collider { Size = new Vector3(4, 1, 4), IsTrigger = true });
        var collided = new List<(Entity, Entity)>();
        var entered = new List<(Entity, Entity)>();
        _ = Physics.Collided.Connect((a, b, _) => collided.Add((a, b)));
        _ = Physics.SensorEntered.Connect((s, o) => entered.Add((s, o)));

        Run(3);

        Assert.Empty(collided); // no EventInterest: the contacts of the box with the ground are not reported
        Assert.Contains((zone, box), entered);
    }

    [Fact]
    public void ABodyAnEntityListensToReportsItsCollisionsWithTheSurfaceAndHowFastItCame()
    {
        Entity ground = Spawn(new Double3(0, -1, 0));
        Physics.AddBody(ground, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(50, 1, 50)), Motion = MotionKind.Static, Material = new PhysicsMaterial(surface: "stone") });
        Entity box = Crate(new Double3(0, 2, 0));
        Physics.EventInterest = entity => entity == box;
        var collided = new List<(Entity First, Entity Second, ContactInfo Info)>();
        _ = Physics.Collided.Connect((a, b, info) => collided.Add((a, b, info)));

        Run(2);

        (Entity first, Entity second, ContactInfo info) = Assert.Single(collided);
        Assert.Equal(new HashSet<Entity> { ground, box }, new HashSet<Entity> { first, second });
        float sign = first == ground ? 1 : -1; // the normal points from the first to the second
        Assert.Equal(sign, info.Normal.Y, 0.05f);
        Assert.InRange(info.Speed, 4.5f, 6.5f); // about 1.5 m of free fall: sqrt(2 g h)
        Assert.InRange(info.Point.Y, -0.1, 0.1);
        Assert.Equal(first == ground ? "stone" : "", info.FirstSurface);
        Assert.Equal(first == ground ? "" : "stone", info.SecondSurface);
    }

    [Fact]
    public void TheInterestCanChangeWhileTheBodyLives()
    {
        _ = Ground();
        Entity box = Crate(new Double3(0, 3, 0), new Rigidbody { LinearDamping = 0 });
        bool wanted = false;
        Physics.EventInterest = entity => entity == box && wanted;
        var collided = new List<Entity>();
        _ = Physics.Collided.Connect((a, b, _) => collided.Add(a == box ? b : a));
        Physics.SyncComponents();
        Assert.True(Physics.HasBody(box));

        wanted = true; // a behaviour that listens was added
        Physics.RefreshEvents(box);
        Run(2);
        Assert.Single(collided);

        // Off again: the box is lifted and falls once more, unreported.
        wanted = false;
        Physics.RefreshEvents(box);
        collided.Clear();
        Physics.SetLinearVelocity(box, new Vector3(0, 8, 0));
        Physics.Wake(box);
        Run(3);
        Assert.Empty(collided);
    }

    [Fact]
    public void ABodyMadeOfSeveralCollidersReportsOneStartAndOneEnd()
    {
        _ = Ground();
        Entity body = Spawn(new Double3(0, 1, 0));
        Ecs.Set(body, new Rigidbody());
        Entity left = Spawn(new Double3(-0.6, 0, 0), parent: body);
        Ecs.Set(left, new Collider { Size = Vector3.One });
        Entity right = Spawn(new Double3(0.6, 0, 0), parent: body);
        Ecs.Set(right, new Collider { Size = Vector3.One });
        Physics.EventInterest = entity => entity == body;
        int began = 0;
        int ended = 0;
        _ = Physics.Collided.Connect((_, _, _) => began++);
        _ = Physics.ContactEnded.Connect((_, _) => ended++);

        Run(2);
        Assert.Equal(1, began); // both boxes land on the ground in the same step: one pair of bodies
        Assert.False(Physics.IsAwake(body));
        Assert.Equal(0, ended); // it fell asleep on the ground: that does not end the contact

        Physics.Wake(body);
        Physics.SetLinearVelocity(body, new Vector3(0, 6, 0));
        Run(0.5);
        Assert.Equal(1, ended);
    }

    [Fact]
    public void ATriggerReportsEnterThenExitOnceEach()
    {
        Physics.Gravity = Vector3.Zero;
        Entity zone = Spawn(new Double3(0, 0, 0));
        Ecs.Set(zone, new Collider { Size = new Vector3(2, 2, 2), IsTrigger = true });
        Entity box = Crate(new Double3(-6, 0, 0), new Rigidbody { InitialLinearVelocity = new Vector3(4, 0, 0) });
        var log = new List<string>();
        _ = Physics.SensorEntered.Connect((s, o) => log.Add(s == zone && o == box ? "enter" : "?"));
        _ = Physics.SensorExited.Connect((s, o) => log.Add(s == zone && o == box ? "exit" : "?"));

        Run(4);

        Assert.Equal(["enter", "exit"], log);
    }

    [Fact]
    public void ADestroyedEntityEndsItsPairsForTheOneThatStaysAndGetsNothingItself()
    {
        Physics.Gravity = Vector3.Zero;
        Entity zone = Spawn(new Double3(0, 0, 0));
        Ecs.Set(zone, new Collider { Size = new Vector3(6, 6, 6), IsTrigger = true });
        Entity box = Crate(new Double3(0, 0, 0));
        var exited = new List<(Entity, Entity)>();
        _ = Physics.SensorExited.Connect((s, o) => exited.Add((s, o)));
        var entered = new List<(Entity, Entity)>();
        _ = Physics.SensorEntered.Connect((s, o) => entered.Add((s, o)));
        Run(0.25);
        Assert.Equal([(zone, box)], entered);
        Assert.Empty(exited);

        Ecs.Destroy(box);
        Run(0.25);

        Assert.Equal([(zone, box)], exited); // delivered once, for the zone; the box is dead and the callbacks of a dead entity are not called
    }

    [Fact]
    public void ABodyTakenOffAnEntityThatLivesEndsItsPairsToo()
    {
        Physics.Gravity = Vector3.Zero;
        Entity zone = Spawn(new Double3(0, 0, 0));
        Ecs.Set(zone, new Collider { Size = new Vector3(6, 6, 6), IsTrigger = true });
        Entity box = Crate(new Double3(0, 0, 0));
        int exits = 0;
        int enters = 0;
        _ = Physics.SensorExited.Connect((_, _) => exits++);
        _ = Physics.SensorEntered.Connect((_, _) => enters++);
        Run(0.25);

        Ecs.Remove<Rigidbody>(box); // the body is made again as a static one: the box left the zone's sight for a moment
        Run(0.25);

        Assert.Equal(1, exits);
        Assert.Equal(1, enters); // a static box inside a static zone: no new contact
    }

    [Fact]
    public void AStartThatNeverReachedACallbackIsNotFollowedByAnEnd()
    {
        _ = Ground();
        Entity first = Crate(new Double3(-3, 1, 0));
        Entity second = Crate(new Double3(3, 1, 0));
        Physics.EventInterest = entity => entity == first || entity == second;
        var collided = new List<Entity>();
        var ended = new List<Entity>();
        _ = Physics.Collided.Connect((a, b, _) =>
        {
            Entity box = a == first || a == second ? a : b;
            collided.Add(box);
            if (box == first)
            {
                Ecs.Destroy(second); // the callback of the first start removes the second box before its own start is delivered
            }
        });
        _ = Physics.ContactEnded.Connect((a, b) => ended.Add(a == first || a == second ? a : b));

        Run(2);

        Assert.Equal([first], collided);
        Assert.DoesNotContain(second, ended);
    }

    [Fact]
    public void EventsComeInTheSameOrderWhateverTheThreads()
    {
        var orders = new List<List<Entity>>();
        for (int run = 0; run < 3; run++)
        {
            using var ecs = new World();
            using var physics = new PhysicsWorld(ecs, new PhysicsOptions { ThreadCount = 4, StepRate = 64, Interpolate = false, TempBufferBytes = 4 * 1024 * 1024, MaxBodies = 2048 });
            Entity ground = ecs.CreateEntity();
            ecs.Set(ground, new Transform(new Double3(0, -1, 0), Quaternion.Identity, Vector3.One));
            ecs.Set(ground, new Collider { Size = new Vector3(100, 2, 100) });
            var boxes = new List<Entity>();
            for (int i = 0; i < 24; i++)
            {
                Entity box = ecs.CreateEntity();
                ecs.Set(box, new Transform(new Double3((i * 2) - 24, 0.75, 0), Quaternion.Identity, Vector3.One));
                ecs.Set(box, new Collider { Size = Vector3.One });
                ecs.Set(box, new Rigidbody());
                boxes.Add(box);
            }

            physics.EventInterest = _ => true;
            var order = new List<Entity>();
            _ = physics.Collided.Connect((a, b, _) => order.Add(a == ground ? b : a));
            for (int frame = 0; frame < 24; frame++)
            {
                physics.Update(1f / 64);
                ecs.Progress(1f / 64);
            }

            Assert.Equal(boxes.Count, order.Count);
            Assert.Equal(boxes, order); // all land in the same step: by entity, not by whichever thread was first
            orders.Add(order);
        }

        Assert.Equal(orders[0], orders[1]);
        Assert.Equal(orders[0], orders[2]);
    }

    [Fact]
    public void AStepWithTooManyEventsLosesOnlyWhoWokeAndSleptAndCountsIt()
    {
        NativeRequirements.Require(typeof(Weft.Native.Jolt.Jolt).Assembly, "jolt");
        using var ecs = new World();
        using var physics = new PhysicsWorld(ecs, new PhysicsOptions { ThreadCount = 1, StepRate = 64, Interpolate = false, TempBufferBytes = 4 * 1024 * 1024, MaxBodies = 2048, EventCapacity = 2 });
        Entity ground = ecs.CreateEntity();
        ecs.Set(ground, new Transform(new Double3(0, -1, 0), Quaternion.Identity, Vector3.One));
        ecs.Set(ground, new Collider { Size = new Vector3(100, 2, 100) });
        for (int i = 0; i < 12; i++)
        {
            Entity box = ecs.CreateEntity();
            ecs.Set(box, new Transform(new Double3((i * 2) - 12, 0.75, 0), Quaternion.Identity, Vector3.One));
            ecs.Set(box, new Collider { Size = Vector3.One });
            ecs.Set(box, new Rigidbody());
        }

        physics.EventInterest = _ => true;
        int collided = 0;
        _ = physics.Collided.Connect((_, _, _) => collided++);
        for (int frame = 0; frame < 24; frame++)
        {
            physics.Update(1f / 64);
        }

        Assert.Equal(12, collided); // a start or an end that is lost would leave what counts them wrong for good
        Assert.True(physics.DroppedEvents >= 10, $"dropped {physics.DroppedEvents}"); // the bodies woke when they were made
    }

    // ---- Bodies that sleep

    private List<string> LogOf(Entity zone, Entity body)
    {
        var log = new List<string>();
        _ = Physics.SensorEntered.Connect((s, o) => log.Add(s == zone && o == body ? "enter" : "?"));
        _ = Physics.SensorExited.Connect((s, o) => log.Add(s == zone && o == body ? "exit" : "?"));
        return log;
    }

    private Entity Zone(Double3 position, float size = 4)
    {
        Entity zone = Spawn(position);
        Ecs.Set(zone, new Collider { Size = new Vector3(size), IsTrigger = true });
        return zone;
    }

    [Fact]
    public void AKinematicBodyThatStandsStillInATriggerStaysInIt()
    {
        Physics.Gravity = Vector3.Zero;
        Entity zone = Zone(default);
        Entity platform = Crate(default, new Rigidbody { Motion = RigidbodyMotion.Kinematic });
        List<string> log = LogOf(zone, platform);

        Run(2);
        Assert.Equal(["enter"], log);

        Ecs.Set(platform, new Transform(new Double3(10, 0, 0), Quaternion.Identity, Vector3.One));
        Run(0.5);
        Assert.Equal(["enter", "exit"], log);
    }

    [Fact]
    public void ATriggerThatMovesAwayFromASleepingBodyReportsTheExit()
    {
        Physics.Gravity = Vector3.Zero;
        Entity crate = Crate(default);
        Entity zone = Spawn(new Double3(-10, 0, 0));
        Ecs.Set(zone, new Collider { Size = new Vector3(4), IsTrigger = true });
        Ecs.Set(zone, new Rigidbody { Motion = RigidbodyMotion.Kinematic });
        Run(1);
        Assert.False(Physics.IsAwake(crate));
        List<string> log = LogOf(zone, crate);

        for (int round = 0; round < 2; round++)
        {
            Ecs.Set(zone, new Transform(default(Double3), Quaternion.Identity, Vector3.One));
            Run(1);
            Ecs.Set(zone, new Transform(new Double3(10, 0, 0), Quaternion.Identity, Vector3.One));
            Run(1);
        }

        Assert.False(Physics.IsAwake(crate));
        Assert.Equal(["enter", "exit", "enter", "exit"], log);
    }

    [Fact]
    public void ABodyThatSleptInATriggerLeavesItWhenItIsTeleported()
    {
        Physics.Gravity = Vector3.Zero;
        Entity zone = Zone(default);
        Entity crate = Crate(default);
        List<string> log = LogOf(zone, crate);
        Run(2);
        Assert.False(Physics.IsAwake(crate));
        Assert.Equal(["enter"], log);

        Physics.Teleport(crate, new Double3(20, 0, 0), Quaternion.Identity);
        Run(0.25);
        Physics.Teleport(crate, default, Quaternion.Identity);
        Run(0.25);

        Assert.Equal(["enter", "exit", "enter"], log);
    }

    [Fact]
    public void ATriggerThatIsPutElsewhereFindsTheBodiesThatSleepThere()
    {
        Physics.Gravity = Vector3.Zero;
        Entity crate = Crate(new Double3(20, 0, 0));
        Entity zone = Zone(default);
        Run(1);
        Assert.False(Physics.IsAwake(crate));
        List<string> log = LogOf(zone, crate);

        Physics.Teleport(zone, new Double3(20, 0, 0), Quaternion.Identity);
        Run(0.25);
        Physics.Teleport(zone, default, Quaternion.Identity);
        Run(0.25);

        Assert.Equal(["enter", "exit"], log);
    }

    [Fact]
    public void AStandingTriggerStaysWhereItIsAndReportsNeitherWallsNorOtherTriggers()
    {
        Entity ground = Ground();
        Entity zone = Zone(default);
        Entity other = Zone(new Double3(1, 0, 0));
        int events = 0;
        _ = Physics.SensorEntered.Connect((_, _) => events++);
        Run(0.1);

        Physics.SetLinearVelocity(zone, new Vector3(5, 0, 0));
        Physics.AddImpulse(zone, new Vector3(1e6f, 0, 0));
        Run(1);

        Assert.Equal(0, events);
        Assert.Equal(default, Physics.Pose(zone).Position);
        Assert.True(Ecs.IsAlive(ground) && Ecs.IsAlive(other));
    }

    [Fact]
    public void ACollisionThatEndedWhileTheBodySleptIsReportedWhenItWakes()
    {
        Entity plate = Spawn(new Double3(0, -0.5, 0));
        Ecs.Set(plate, new Collider { Size = new Vector3(4, 1, 4) });
        Entity crate = Crate(new Double3(0, 0.5, 0));
        Physics.EventInterest = entity => entity == crate;
        var log = new List<string>();
        _ = Physics.Collided.Connect((_, _, _) => log.Add("enter"));
        _ = Physics.ContactEnded.Connect((_, _) => log.Add("exit"));
        Run(2);
        Assert.False(Physics.IsAwake(crate));

        Physics.Wake(crate); // wakes where it is: nothing ended
        Run(2);
        Assert.Equal(["enter"], log);
        Assert.False(Physics.IsAwake(crate));

        Physics.Teleport(crate, new Double3(0, 5, 0), Quaternion.Identity);
        Run(0.25);
        Assert.Equal(["enter", "exit"], log);
        Run(2);
        Assert.Equal(["enter", "exit", "enter"], log[..3]); // it fell on the plate again
    }
}
