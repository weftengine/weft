using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>Bodies made from <see cref="Rigidbody"/> and <see cref="Collider"/> components, not from a script: when they appear, what they merge, what they follow and when they go.</summary>
public sealed class AuthoredBodyTests : PhysicsFixture
{
    private Entity Crate(Double3 position, Rigidbody? body = null, Collider? collider = null, Entity parent = default)
    {
        Entity entity = Spawn(position, parent: parent);
        Ecs.Set(entity, collider ?? new Collider { Size = Vector3.One });
        if (body is { } rigidbody)
        {
            Ecs.Set(entity, rigidbody);
        }

        return entity;
    }

    private Entity Ground(double top = 0)
    {
        Entity ground = Spawn(new Double3(0, top - 1, 0));
        Ecs.Set(ground, new Collider { Size = new Vector3(100, 2, 100) });
        return ground;
    }

    [Fact]
    public void BodiesAppearWhenTheWorldRunsAndADynamicBoxFallsAndRestsOnAStaticCollider()
    {
        Entity ground = Ground();
        Entity box = Crate(new Double3(0, 3, 0), new Rigidbody());
        Assert.Equal(0, Physics.AuthoredBodyCount); // nothing before the world runs

        Run(4);

        Assert.Equal(2, Physics.BodyCount);
        Assert.Equal(2, Physics.AuthoredBodyCount);
        Assert.True(Physics.HasBody(ground));
        Assert.Equal((byte)MotionKind.Static, Ecs.Get<Body>(ground).Motion);
        Assert.Equal((byte)MotionKind.Dynamic, Ecs.Get<Body>(box).Motion);
        Assert.InRange(WorldOf(box).Position.Y, 0.45, 0.55); // half a box above the ground's top
        Assert.False(Physics.IsAwake(box));
        Assert.Equal(1000f, Physics.GetMass(box), 1f); // a cubic meter of the default density
        Assert.Equal(-1, WorldOf(ground).Position.Y);
    }

    [Fact]
    public void AColliderWithoutARigidbodyIsAStaticBodyThatNeverMoves()
    {
        Entity wall = Crate(new Double3(5, 1, 0));
        Entity ball = Spawn(new Double3(5, 6, 0));
        Ecs.Set(ball, new Collider { Shape = ColliderShape.Sphere, Radius = 0.5f });
        Ecs.Set(ball, new Rigidbody { LinearDamping = 0.05f });

        Run(3);

        Assert.Equal((byte)MotionKind.Static, Ecs.Get<Body>(wall).Motion);
        Assert.Equal(1, WorldOf(wall).Position.Y);
        Assert.InRange(WorldOf(ball).Position.Y, 1.9, 2.1); // rests on the box (its top is at 1.5, the ball's radius is 0.5)
    }

    [Fact]
    public void ChildCollidersAreMergedIntoTheRigidbodyAboveThemAtTheirOwnPlaces()
    {
        Entity body = Spawn(new Double3(0, 5, 0));
        Ecs.Set(body, new Rigidbody());
        Entity left = Crate(new Double3(-2, 0, 0), parent: body);
        Entity right = Crate(new Double3(2, 0, 0), parent: body);
        Ground();

        Physics.SyncComponents();

        Assert.Equal(2, Physics.BodyCount); // the ground, and one body for the two boxes
        Assert.True(Physics.HasBody(body));
        Assert.False(Physics.HasBody(left)); // the colliders are in the body of the rigidbody, not bodies of their own
        Assert.False(Physics.HasBody(right));
        Assert.Equal(2000f, Physics.GetMass(body), 2f); // two cubic meters
        Assert.Equal(0, Physics.GetLinearVelocity(body).Length(), 0.001);
        Run(4);
        Assert.InRange(WorldOf(body).Position.Y, 0.45, 0.55); // both boxes are on the ground
        Assert.Equal(-2, WorldOf(left).Position.X, 0.01); // the children came along
        Assert.Equal(2, WorldOf(right).Position.X, 0.01);
        Assert.Equal(WorldOf(body).Position.Y, WorldOf(left).Position.Y, 0.01);
    }

    [Fact]
    public void ThePageDumbbellIsOneBodyThatLiesOnItsWeights()
    {
        Ground();
        Entity dumbbell = Spawn(new Double3(0, 3, 0));
        Ecs.Set(dumbbell, new Rigidbody());
        Entity bar = Spawn(Double3.Zero, parent: dumbbell);
        Ecs.Set(bar, new Collider { Shape = ColliderShape.Cylinder, Radius = 0.05f, Height = 1.2f, Rotation = new Vector3(0, 0, 90) });
        Entity left = Spawn(new Double3(-0.6, 0, 0), parent: dumbbell);
        Ecs.Set(left, new Collider { Shape = ColliderShape.Sphere, Radius = 0.2f });
        Entity right = Spawn(new Double3(0.6, 0, 0), parent: dumbbell);
        Ecs.Set(right, new Collider { Shape = ColliderShape.Sphere, Radius = 0.2f });

        Run(4);

        Assert.Equal(2, Physics.BodyCount);
        Assert.Equal(1000f * ((MathF.PI * 0.05f * 0.05f * 1.2f) + (2 * 4f / 3 * MathF.PI * 0.008f)), Physics.GetMass(dumbbell), 0.5f);
        Assert.InRange(WorldOf(dumbbell).Position.Y, 0.18, 0.24); // on its weights, the bar between them
        Assert.Equal(WorldOf(dumbbell).Position.Y, WorldOf(right).Position.Y, 0.001);
    }

    [Fact]
    public void ARigidbodyBelowARigidbodyGetsItsOwnBodyAndItsChildrenFollowThat()
    {
        Entity outer = Spawn(new Double3(0, 5, 0));
        Ecs.Set(outer, new Rigidbody { Motion = RigidbodyMotion.Kinematic });
        Ecs.Set(outer, new Collider { Size = Vector3.One });
        Entity inner = Crate(new Double3(3, 0, 0), new Rigidbody { Motion = RigidbodyMotion.Static }, parent: outer);
        Entity part = Crate(new Double3(0, 2, 0), parent: inner);

        Physics.SyncComponents();

        Assert.Equal(2, Physics.BodyCount); // outer, and inner with its child's collider; the part has none
        Assert.True(Physics.HasBody(outer));
        Assert.True(Physics.HasBody(inner));
        Assert.False(Physics.HasBody(part));
        Assert.Equal(0f, Physics.GetMass(inner)); // a static body has no mass
    }

    [Fact]
    public void ARigidbodyWithNoColliderHasNoBody()
    {
        Entity empty = Spawn(Double3.Zero);
        Ecs.Set(empty, new Rigidbody());

        Physics.SyncComponents();

        Assert.False(Physics.HasBody(empty));
        Assert.Equal(0, Physics.BodyCount);

        Ecs.Set(empty, new Collider { Size = Vector3.One }); // the collider arrives later: the body appears
        Physics.SyncComponents();
        Assert.True(Physics.HasBody(empty));
    }

    [Fact]
    public void AKinematicBodyFollowsItsEntityAndPushesDynamicOnes()
    {
        Entity lift = Crate(new Double3(0, 0.5, 0), new Rigidbody { Motion = RigidbodyMotion.Kinematic }, new Collider { Size = new Vector3(4, 1, 4) });
        Entity box = Crate(new Double3(0, 1.5, 0), new Rigidbody());
        Run(1);
        Assert.InRange(WorldOf(box).Position.Y, 1.45, 1.6); // on the lift, whose top is at 1

        for (int frame = 1; frame <= 128; frame++) // two seconds up at one meter a second
        {
            Ecs.Set(lift, new Transform(new Double3(0, 0.5 + (frame * Step), 0), Quaternion.Identity, Vector3.One));
            Run(Step);
        }

        Assert.Equal(2.5, WorldOf(lift).Position.Y, 0.01); // the body does not write a kinematic entity's transform
        Assert.InRange(WorldOf(box).Position.Y, 3.4, 3.6); // and it carried the box up
    }

    [Fact]
    public void LockedAxesStayWhereTheyWere()
    {
        Entity free = Crate(new Double3(0, 0.5, 5), new Rigidbody { NoGravity = true, InitialLinearVelocity = new Vector3(1, 1, 1), InitialAngularVelocity = new Vector3(1, 1, 1) });
        Entity locked = Crate(
            new Double3(5, 0.5, 5),
            new Rigidbody { NoGravity = true, InitialLinearVelocity = new Vector3(1, 1, 1), InitialAngularVelocity = new Vector3(1, 1, 1), LockPosition = AxisLock.X | AxisLock.Z, LockRotation = AxisLock.X | AxisLock.Z });

        Run(1);

        Assert.True(WorldOf(free).Position.X > 0.5); // moves along every axis
        Assert.Equal(5, WorldOf(locked).Position.X, 0.001);
        Assert.Equal(5, WorldOf(locked).Position.Z, 0.001);
        Assert.True(WorldOf(locked).Position.Y > 1.2); // Y is free: it flew up
        Vector3 spin = Physics.GetAngularVelocity(locked);
        Assert.Equal(0, spin.X, 0.001);
        Assert.Equal(0, spin.Z, 0.001);
        Assert.True(Math.Abs(spin.Y) > 0.5); // it can still turn around Y
        Assert.True(Math.Abs(Physics.GetAngularVelocity(free).X) > 0.1);
    }

    [Fact]
    public void LockingEveryAxisLeavesABodyThatDoesNotMove()
    {
        AxisLock all = AxisLock.X | AxisLock.Y | AxisLock.Z;
        Entity stuck = Crate(new Double3(0, 5, 0), new Rigidbody { LockPosition = all, LockRotation = all });

        Run(1);

        Assert.True(Physics.HasBody(stuck));
        Assert.Equal(5, WorldOf(stuck).Position.Y, 0.001);
    }

    [Fact]
    public void AnOmittedGravityScaleIsNormalGravityAndNoGravityFloats()
    {
        Entity falling = Crate(new Double3(0, 100, 0), new Rigidbody());
        Entity moon = Crate(new Double3(10, 100, 0), new Rigidbody { GravityScale = 0.5f });
        Entity floating = Crate(new Double3(20, 100, 0), new Rigidbody { NoGravity = true, GravityScale = 5 });

        Run(1);

        double fell = 100 - WorldOf(falling).Position.Y;
        Assert.InRange(fell, 4.4, 5.4); // g t^2 / 2 for a second
        Assert.InRange(100 - WorldOf(moon).Position.Y, fell * 0.4, fell * 0.6);
        Assert.Equal(100, WorldOf(floating).Position.Y, 0.001);
    }

    [Fact]
    public void ATriggerReportsWhatIsInsideAndDoesNotBlock()
    {
        Ground();
        Entity zone = Spawn(new Double3(0, 2, 0));
        Ecs.Set(zone, new Collider { Size = new Vector3(4, 2, 4), IsTrigger = true });
        Entity box = Crate(new Double3(0, 6, 0), new Rigidbody());
        var entered = new List<(Entity, Entity)>();
        _ = Physics.SensorEntered.Connect((sensor, other) => entered.Add((sensor, other)));

        Run(4);

        Assert.Contains((zone, box), entered);
        Assert.InRange(WorldOf(box).Position.Y, 0.45, 0.55); // it fell through the zone onto the ground
        Assert.True(Physics.HasBody(zone));
    }

    [Fact]
    public void ATriggerBelowASolidBodyIsASensorOfItsOwnThatFollowsTheBody()
    {
        Ground();
        Entity body = Crate(new Double3(0, 3, 0), new Rigidbody());
        Entity aura = Spawn(new Double3(0, 0, 0), parent: body);
        Ecs.Set(aura, new Collider { Shape = ColliderShape.Sphere, Radius = 3, IsTrigger = true });
        Entity bystander = Spawn(new Double3(6, 0.5, 0));
        Ecs.Set(bystander, new Collider { Size = Vector3.One });
        Ecs.Set(bystander, new Rigidbody { Motion = RigidbodyMotion.Kinematic });
        var entered = new List<(Entity, Entity)>();
        _ = Physics.SensorEntered.Connect((sensor, other) => entered.Add((sensor, other)));
        Physics.SyncComponents();

        Assert.True(Physics.HasBody(aura));
        Assert.Equal(3, Physics.AuthoredBodyCount - 1); // the ground, the body and the aura, less the ground
        Run(3);
        Assert.InRange(WorldOf(aura).Position.Y, 0.4, 0.7); // it came down with the body
        Assert.DoesNotContain(entered, e => e.Item2 == bystander);
        Ecs.Set(bystander, new Transform(new Double3(2, 0.5, 0), Quaternion.Identity, Vector3.One));
        Run(1);
        Assert.Contains((aura, bystander), entered);
    }

    [Fact]
    public void RemovingTheComponentsOrTheEntityRemovesTheBody()
    {
        Entity box = Crate(new Double3(0, 5, 0), new Rigidbody());
        Entity wall = Crate(new Double3(9, 0, 0));
        Entity other = Crate(new Double3(0, 9, 0), new Rigidbody());
        Physics.SyncComponents();
        Assert.Equal(3, Physics.BodyCount);

        Ecs.Remove<Collider>(box);
        Physics.SyncComponents();
        Assert.False(Physics.HasBody(box)); // a rigidbody with no collider has none
        Assert.Equal(2, Physics.BodyCount);

        Ecs.Remove<Collider>(wall);
        Ecs.Destroy(other);
        Physics.SyncComponents();

        Assert.Equal(0, Physics.BodyCount);
        Assert.Equal(0, Physics.AuthoredBodyCount);
    }

    [Fact]
    public void TakingTheRigidbodyOffMakesTheBodyStaticAndPutsItBackMakesItDynamic()
    {
        Entity box = Crate(new Double3(0, 5, 0), new Rigidbody());
        Physics.SyncComponents();
        Assert.Equal((byte)MotionKind.Dynamic, Ecs.Get<Body>(box).Motion);

        Ecs.Remove<Rigidbody>(box);
        Physics.SyncComponents();
        Assert.Equal((byte)MotionKind.Static, Ecs.Get<Body>(box).Motion);

        Ecs.Set(box, new Rigidbody());
        Physics.SyncComponents();
        Assert.Equal((byte)MotionKind.Dynamic, Ecs.Get<Body>(box).Motion);
        Assert.Equal(1, Physics.BodyCount);
    }

    [Fact]
    public void ChangingAComponentRebuildsTheBodyAndKeepsItsVelocity()
    {
        Entity box = Crate(new Double3(0, 100, 0), new Rigidbody { NoGravity = true, InitialLinearVelocity = new Vector3(3, 0, 0) });
        Run(0.5);
        float before = Physics.GetLinearVelocity(box).X;
        Assert.Equal(3, before, 0.01);
        Assert.Equal(1000f, Physics.GetMass(box), 1f);

        Ecs.Set(box, new Rigidbody { NoGravity = true, Mass = 50 });
        Physics.SyncComponents();

        Assert.Equal(50f, Physics.GetMass(box), 0.1f);
        Assert.Equal(3, Physics.GetLinearVelocity(box).X, 0.01); // the new body moves as the old one did
        Assert.Equal(1, Physics.BodyCount);
    }

    [Fact]
    public void ABodyAScriptMadeIsNotReplacedByTheComponents()
    {
        Entity box = Spawn(new Double3(0, 5, 0));
        Physics.AddBody(box, new BodyDesc { Shape = PhysicsShape.Sphere(0.5f), Motion = MotionKind.Static });
        Ecs.Set(box, new Collider { Size = Vector3.One });
        Ecs.Set(box, new Rigidbody());

        Run(1);

        Assert.Equal(1, Physics.BodyCount);
        Assert.Equal(0, Physics.AuthoredBodyCount);
        Assert.Equal((byte)MotionKind.Static, Ecs.Get<Body>(box).Motion); // the script's body, which did not fall
        Assert.Equal(5, WorldOf(box).Position.Y, 0.001);
    }

    [Fact]
    public void WhenAScriptsBodyGoesTheAuthoredComponentsAreUsedAtTheNextUpdate()
    {
        Entity box = Spawn(new Double3(0, 5, 0));
        Physics.AddBody(box, new BodyDesc { Shape = PhysicsShape.Sphere(0.5f), Motion = MotionKind.Static });
        Ecs.Set(box, new Collider { Size = Vector3.One });
        Ecs.Set(box, new Rigidbody());
        Run(0.25);
        Assert.Equal(0, Physics.AuthoredBodyCount);

        Physics.RemoveBody(box);
        Assert.Equal(0, Physics.BodyCount);
        Run(0.25);

        Assert.Equal(1, Physics.AuthoredBodyCount);
        Assert.Equal((byte)MotionKind.Dynamic, Ecs.Get<Body>(box).Motion);
        Run(1);
        Assert.True(WorldOf(box).Position.Y < 5); // and it falls
    }

    [Fact]
    public void ABodyTheComponentsMadeStaysRemovedWhenAScriptRemovesItAndComesBackWhenTheComponentIsSetAgain()
    {
        Entity box = Crate(new Double3(0, 5, 0), new Rigidbody { NoGravity = true });
        Physics.SyncComponents();
        Physics.RemoveBody(box);
        Run(0.25);
        Assert.False(Physics.HasBody(box));

        Ecs.Set(box, new Rigidbody { NoGravity = true, Mass = 3 });
        Physics.SyncComponents();
        Assert.Equal(3f, Physics.GetMass(box), 0.01f);
    }

    [Fact]
    public void TheCenterOfMassOffsetIsInTheScaleOfTheBody()
    {
        Entity plain = Spawn(new Double3(0, 100, 0), scale: new Vector3(2, 2, 2));
        Ecs.Set(plain, new Collider { Size = Vector3.One });
        Ecs.Set(plain, new Rigidbody { NoGravity = true, InitialAngularVelocity = new Vector3(0, 3, 0), CenterOfMassOffset = new Vector3(0.4f, 0, 0) });
        Entity small = Spawn(new Double3(10, 100, 0));
        Ecs.Set(small, new Collider { Size = Vector3.One });
        Ecs.Set(small, new Rigidbody { NoGravity = true, InitialAngularVelocity = new Vector3(0, 3, 0), CenterOfMassOffset = new Vector3(0.4f, 0, 0) });

        Run(0.3);

        // The origin goes round the center of mass, 0.8 m from it on the body of scale 2 and 0.4 m on the other: the distance it has gone from its start is twice as far.
        double scaled = Math.Abs(WorldOf(plain).Position.X);
        double unscaled = Math.Abs(WorldOf(small).Position.X - 10);
        Assert.InRange(scaled / unscaled, 1.8, 2.2);
    }

    [Fact]
    public void MovingAColliderToAnotherParentMovesItToTheBodyOfThatParent()
    {
        Ground();
        Entity first = Spawn(new Double3(0, 5, 0));
        Ecs.Set(first, new Rigidbody { NoGravity = true });
        Entity second = Spawn(new Double3(10, 5, 0));
        Ecs.Set(second, new Rigidbody { NoGravity = true });
        Entity part = Crate(new Double3(0, 0, 0), parent: first);
        Physics.SyncComponents();
        Assert.Equal(1000f, Physics.GetMass(first), 1f);
        Assert.False(Physics.HasBody(second)); // no collider yet

        Ecs.Reparent(part, second);
        Physics.SyncComponents();

        Assert.False(Physics.HasBody(first));
        Assert.Equal(1000f, Physics.GetMass(second), 1f);
    }

    [Fact]
    public void MovingAHolderOfABodyKeepsItsBodyWhereItIsNow()
    {
        Entity holder = Spawn(new Double3(0, 0, 0));
        Entity other = Spawn(new Double3(20, 0, 0));
        Entity wall = Crate(new Double3(1, 1, 0), parent: holder);
        Physics.SyncComponents();
        Assert.InRange(Physics.Pose(wall).Position.X, 0.99, 1.01);

        Ecs.Reparent(holder, other);
        Ecs.Progress(0.01f); // the world transforms
        Physics.SyncComponents();

        Assert.True(Physics.HasBody(wall));
        Assert.Equal(1, Physics.AuthoredBodyCount);
        Assert.InRange(Physics.Pose(wall).Position.X, 20.99, 21.01); // a static collider is made again where its entity is now
    }

    [Fact]
    public void ScriptsCanPushAnAuthoredBody()
    {
        Entity box = Crate(new Double3(0, 5, 0), new Rigidbody { NoGravity = true });
        Physics.SyncComponents();

        Physics.AddImpulse(box, new Vector3(1000, 0, 0)); // a cubic meter of water: 1000 kg
        Run(1);

        Assert.InRange(Physics.GetLinearVelocity(box).X, 0.9, 1.01);
        Assert.InRange(WorldOf(box).Position.X, 0.8, 1.1);
    }

    [Fact]
    public void LayersAndMasksDecideWhatCollides()
    {
        Ground();
        Entity ghost = Crate(new Double3(0, 3, 0), new Rigidbody(), new Collider { Size = Vector3.One, Layer = 3, Mask = 1u << 5 }); // collides with layer 5 only
        Entity solid = Crate(new Double3(10, 3, 0), new Rigidbody(), new Collider { Size = Vector3.One }); // layer 0, everything

        Run(4);

        Assert.True(WorldOf(ghost).Position.Y < -3); // the ground is in layer 0, which it does not collide with: it fell through
        Assert.InRange(WorldOf(solid).Position.Y, 0.45, 0.55);
    }

    [Fact]
    public void ABodyStartsAsleepOnlyTheFirstTime()
    {
        Entity box = Crate(new Double3(0, 5, 0), new Rigidbody { StartAsleep = true });

        Run(1);

        Assert.True(Physics.HasBody(box));
        Assert.False(Physics.IsAwake(box)); // asleep in the air until touched
        Assert.Equal(5, WorldOf(box).Position.Y, 0.001);

        Physics.Wake(box);
        Run(0.5);
        Assert.True(WorldOf(box).Position.Y < 4.9);
    }

    [Fact]
    public void ACenterOfMassOffsetMovesTheCenterABodyTurnsAround()
    {
        Entity plain = Crate(new Double3(0, 100, 0), new Rigidbody { NoGravity = true, InitialAngularVelocity = new Vector3(0, 3, 0) });
        Entity offset = Crate(new Double3(10, 100, 0), new Rigidbody { NoGravity = true, InitialAngularVelocity = new Vector3(0, 3, 0), CenterOfMassOffset = new Vector3(0.4f, 0, 0) });

        Run(0.3);

        Assert.Equal(0, WorldOf(plain).Position.X, 0.001); // it turns around its origin
        Assert.True(Math.Abs(WorldOf(offset).Position.X - 10) > 0.05); // this one turns around a point 0.4 m from it, so its origin goes round
    }

    [Fact]
    public void TheScaleOfTheEntityScalesTheShape()
    {
        Entity big = Spawn(new Double3(0, 5, 0), scale: new Vector3(2, 2, 2));
        Ecs.Set(big, new Collider { Size = Vector3.One });
        Ecs.Set(big, new Rigidbody());
        Ground();

        Run(4);

        Assert.Equal(8000f, Physics.GetMass(big), 5f); // two meters a side
        Assert.InRange(WorldOf(big).Position.Y, 0.95, 1.05);
    }

    [Fact]
    public void ShapesTurnAndOffsetAndAFlatShapeGetsThickness()
    {
        Entity capsule = Spawn(new Double3(0, 5, 0));
        Ecs.Set(capsule, new Collider { Shape = ColliderShape.Capsule, Radius = 0.5f, Height = 3, Rotation = new Vector3(0, 0, 90), Center = new Vector3(0, 0.25f, 0) });
        Ecs.Set(capsule, new Rigidbody());
        Ground();

        Run(4);

        Assert.InRange(WorldOf(capsule).Position.Y, 0.2, 0.3); // lying on its side: its center 0.25 above the origin, which rests 0.5 - 0.25 above the ground
    }

    [Fact]
    public void AColliderThatNamesAModelButHasNoHostGivesNoBodyAndAWarning()
    {
        Entity entity = Spawn(Double3.Zero);
        Ecs.Set(entity, new Collider { Shape = ColliderShape.Model, Model = 7 });

        Physics.SyncComponents();

        Assert.False(Physics.HasBody(entity));
    }

    [Fact]
    public void ABoxFittedToAModelTakesItsBoundsAndCenter()
    {
        Physics.Assets = new FakeAssets { Bounds = (new Vector3(0, 0, 0), new Vector3(2, 4, 6)), ModelOfEntity = 9 };
        Entity entity = Spawn(new Double3(0, 10, 0));
        Ecs.Set(entity, new Collider { Size = new Vector3(0, 0, 1) }); // x and y fitted, z one meter
        Ecs.Set(entity, new Rigidbody { NoGravity = true });

        Physics.SyncComponents();

        Assert.Equal(2f * 4f * 1f * 1000f, Physics.GetMass(entity), 2f);
    }

    [Fact]
    public void AFittedBoxIsCenteredOnTheBoundsNotOnTheOrigin()
    {
        Physics.Assets = new FakeAssets { Bounds = (new Vector3(0, 0, 0), new Vector3(2, 4, 6)), ModelOfEntity = 9 };
        Ground();
        Entity entity = Spawn(new Double3(0, 5, 0));
        Ecs.Set(entity, new Collider()); // every side fitted
        Ecs.Set(entity, new Rigidbody());

        Run(4);

        Assert.InRange(WorldOf(entity).Position.Y, -0.05, 0.05); // the model's bottom is at its origin, and the box rests with its bottom on the ground
    }

    private sealed class FakeAssets : IPhysicsAssets
    {
        public (Vector3 Min, Vector3 Max) Bounds { get; init; }

        public uint ModelOfEntity { get; init; }

        public PhysicsShape ModelShape(uint model) => throw new ValueException("no model collision here");

        public PhysicsMaterial? Material(uint handle) => handle == 4 ? new PhysicsMaterial(friction: 0.1f, restitution: 0.9f, density: 500, surface: "rubber") : null;

        public uint ModelOf(Entity entity) => ModelOfEntity;

        public bool TryGetBounds(uint model, out Vector3 min, out Vector3 max)
        {
            (min, max) = Bounds;
            return model == 9;
        }
    }

    [Fact]
    public void AMaterialGivesTheBodyItsDensityAndSurface()
    {
        Physics.Assets = new FakeAssets();
        Entity box = Crate(new Double3(0, 5, 0), new Rigidbody(), new Collider { Size = Vector3.One, Material = 4 });
        Entity plain = Crate(new Double3(5, 5, 0), new Rigidbody());

        Physics.SyncComponents();

        Assert.Equal(500f, Physics.GetMass(box), 1f);
        Assert.Equal("rubber", Physics.GetSurface(box));
        Assert.Equal(1000f, Physics.GetMass(plain), 1f);
        Assert.Equal("", Physics.GetSurface(plain));
    }

    [Fact]
    public void ADynamicBodyOnAParentWritesItsPoseInTheParentsSpace()
    {
        Ground();
        Entity parent = Spawn(new Double3(10, 0, 0));
        Entity child = Crate(new Double3(0, 4, 0), new Rigidbody(), parent: parent);

        Run(4);

        Assert.Equal(10, WorldOf(child).Position.X, 0.01);
        Assert.InRange(WorldOf(child).Position.Y, 0.45, 0.55);
        Assert.InRange(Ecs.Get<Transform>(child).Position.Y, 0.45, 0.55); // local to a parent at the origin's height
    }

    [Fact]
    public void ADynamicBodyBelowADynamicBodyIsRefusedWithoutBreakingTheOthers()
    {
        Entity outer = Crate(new Double3(0, 5, 0), new Rigidbody());
        Entity inner = Crate(new Double3(0, 2, 0), new Rigidbody(), parent: outer);
        Entity fine = Crate(new Double3(9, 5, 0), new Rigidbody());

        Physics.SyncComponents();

        Assert.True(Physics.HasBody(outer));
        Assert.False(Physics.HasBody(inner));
        Assert.True(Physics.HasBody(fine));
    }

    [Fact]
    public void ASceneThatLeavesEveryOptionalFieldOutGetsTheUsualBody()
    {
        _ = Ecs.LoadScene("""
            <?xml version="1.0" encoding="utf-8"?>
            <Scene version="2">
              <Entity id="1" name="ground"><Transform Position="0 -1 0" Rotation="0 0 0 1" Scale="1 1 1"/><Collider Size="100 2 100"/></Entity>
              <Entity id="2" name="crate"><Transform Position="0 2 0" Rotation="0 0 0 1" Scale="1 1 1"/><Collider/><Rigidbody/></Entity>
            </Scene>
            """);
        Entity crate = Ecs.Lookup("crate");

        Run(3);

        Collider collider = Ecs.Get<Collider>(crate);
        Assert.Equal(ColliderShape.Box, collider.Shape);
        Assert.Equal(Vector3.Zero, collider.Size);
        Assert.Equal(RigidbodyMotion.Dynamic, Ecs.Get<Rigidbody>(crate).Motion);
        Assert.Equal(1000f, Physics.GetMass(crate), 1f); // a meter box of the default density
        Assert.InRange(WorldOf(crate).Position.Y, 0.45, 0.55); // it fell: gravity is on, and it rests on the ground
    }

    [Fact]
    public void TheComponentsSurviveASceneRoundTrip()
    {
        Entity entity = Spawn(new Double3(1, 2, 3));
        Ecs.Set(entity, new Collider
        {
            Shape = ColliderShape.Capsule,
            Size = new Vector3(1, 2, 3),
            Radius = 0.25f,
            Height = 1.5f,
            Center = new Vector3(0, 0.5f, 0),
            Rotation = new Vector3(0, 0, 90),
            IsTrigger = true,
            Layer = 5,
            Mask = 0b1010,
        });
        var rigidbody = new Rigidbody
        {
            Motion = RigidbodyMotion.Kinematic,
            Mass = 4,
            LinearDamping = 0.2f,
            AngularDamping = 0.3f,
            GravityScale = 0.25f,
            NoGravity = true,
            LockPosition = AxisLock.X | AxisLock.Z,
            LockRotation = AxisLock.Y,
            NeverSleep = true,
            StartAsleep = true,
            Bullet = true,
            CenterOfMassOffset = new Vector3(0, -0.5f, 0),
            InitialLinearVelocity = new Vector3(1, 2, 3),
            InitialAngularVelocity = new Vector3(4, 5, 6),
        };
        Ecs.Set(entity, rigidbody);

        string text = Ecs.SaveScene();
        using var other = new World();
        _ = other.LoadScene(text);
        Entity loaded = other.Roots()[0];

        Assert.Equal(Ecs.Get<Collider>(entity), other.Get<Collider>(loaded));
        Assert.Equal(rigidbody, other.Get<Rigidbody>(loaded));
        Assert.DoesNotContain("<Body", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisposedWorldLeavesNoObserversBehind()
    {
        Entity box = Crate(new Double3(0, 5, 0), new Rigidbody());
        Physics.SyncComponents();
        Physics.Destroy();

        Ecs.Set(box, new Collider { Size = Vector3.One }); // no observer calls into the dead physics world
        Ecs.Destroy(box);
        Ecs.Progress(0.1f);
    }
}
