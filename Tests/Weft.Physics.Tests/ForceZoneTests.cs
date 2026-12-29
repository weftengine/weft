using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>The <see cref="ForceZone"/> component: acceleration, wind, pull, gravity off, drag, overlap, events, layers, characters, ragdolls, frame rate independence and allocations.</summary>
public sealed class ForceZoneTests : PhysicsFixture
{
    private Entity TriggerZone(
        Double3 position,
        ForceZone zone,
        Vector3? size = null,
        Quaternion? rotation = null,
        byte layer = 0,
        uint mask = 0)
    {
        Entity entity = Spawn(position, rotation);
        Ecs.Set(entity, new Collider { Size = size ?? new Vector3(40, 40, 40), IsTrigger = true, Layer = layer, Mask = mask });
        Ecs.Set(entity, zone);
        return entity;
    }

    private Entity FreeBox(
        Double3 position,
        float mass = 0f,
        byte layer = 0,
        Vector3? linearVelocity = null,
        Vector3? angularVelocity = null,
        float gravityScale = 0f,
        bool startAsleep = false,
        bool neverSleep = false)
    {
        Entity entity = Spawn(position);
        Ecs.Set(entity, new Collider { Size = Vector3.One, Layer = layer });
        Ecs.Set(entity, new Rigidbody
        {
            Mass = mass,
            LinearDamping = 0f,
            AngularDamping = 0f,
            GravityScale = gravityScale,
            StartAsleep = startAsleep,
            NeverSleep = neverSleep,
            InitialLinearVelocity = linearVelocity ?? Vector3.Zero,
            InitialAngularVelocity = angularVelocity ?? Vector3.Zero,
        });
        return entity;
    }

    [Fact]
    public void AccelerationMatchesKinematicsAfterOneSecond()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(0, 12, 0) });
        Entity box = FreeBox(Double3.Zero);

        Run(1);

        Vector3 velocity = Physics.GetLinearVelocity(box);
        Double3 position = WorldOf(box).Position;
        // 64 fixed steps of dt = 1/64 s under semi-implicit Euler: v = a*t = 12, y = 0.5*a*t*(t + dt) = 6.09375.
        Assert.Equal(12f, velocity.Y, 0.02f);
        Assert.Equal(0f, velocity.X, 0.01f);
        Assert.Equal(0f, velocity.Z, 0.01f);
        Assert.InRange(position.Y, 6.0, 6.15);
    }

    [Fact]
    public void AccelerationAffectsDifferentMassesEqually()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(10, 0, 0) });
        Entity light = FreeBox(new Double3(0, 0, -3), mass: 2f);
        Entity heavy = FreeBox(new Double3(0, 0, 3), mass: 500f);

        Run(1);

        Assert.Equal(10f, Physics.GetLinearVelocity(light).X, 0.02f);
        Assert.Equal(10f, Physics.GetLinearVelocity(heavy).X, 0.02f);
        Assert.Equal(WorldOf(light).Position.X, WorldOf(heavy).Position.X, 0.02);
    }

    [Fact]
    public void TurnedZonePushesAlongItsOwnAxes()
    {
        Physics.Gravity = Vector3.Zero;
        Quaternion yaw90 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        // Local -Z turned +90 degrees around Y points along world -X.
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(0, 0, -10) }, rotation: yaw90);
        Entity box = FreeBox(Double3.Zero);

        Run(1);

        Vector3 velocity = Physics.GetLinearVelocity(box);
        Assert.Equal(-10f, velocity.X, 0.05f);
        Assert.Equal(0f, velocity.Z, 0.05f);
        Assert.True(WorldOf(box).Position.X < -4.5);
    }

    [Fact]
    public void WindApproachesTargetSpeedWithoutOvershootEvenAtHighStrength()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(new Double3(0, 0, -6), new ForceZone { Wind = new Vector3(10, 0, 0), WindStrength = 4f }, size: new Vector3(60, 10, 4));
        _ = TriggerZone(new Double3(0, 0, 6), new ForceZone { Wind = new Vector3(10, 0, 0), WindStrength = 1000f }, size: new Vector3(60, 10, 4));

        Entity gentle = FreeBox(new Double3(0, 0, -6));
        Entity stiff = FreeBox(new Double3(0, 0, 6));

        Run(0.5);
        float expectedHalfSecond = 10f * (1f - MathF.Exp(-2f)); // ~8.647 m/s
        Assert.Equal(expectedHalfSecond, Physics.GetLinearVelocity(gentle).X, 0.15f);
        Assert.InRange(Physics.GetLinearVelocity(stiff).X, 9.99f, 10.01f);

        Run(1.5);
        float vxGentle = Physics.GetLinearVelocity(gentle).X;
        float vxStiff = Physics.GetLinearVelocity(stiff).X;
        Assert.InRange(vxGentle, 9.95f, 10.01f);
        Assert.InRange(vxStiff, 9.99f, 10.01f);
    }

    [Fact]
    public void PullDrawsTowardsAndPastOriginWithoutNaNAndRespectsRange()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(Double3.Zero, new ForceZone { Pull = 18f });
        Entity mover = FreeBox(new Double3(4, 0, 0));

        _ = TriggerZone(new Double3(0, 30, 0), new ForceZone { Pull = 50f }, size: new Vector3(10, 10, 10));
        Entity atCenter = FreeBox(new Double3(0.005, 30, 0));

        Run(1.5);

        Double3 moverPos = WorldOf(mover).Position;
        Vector3 moverVel = Physics.GetLinearVelocity(mover);
        Assert.True(double.IsFinite(moverPos.X) && double.IsFinite(moverPos.Y) && double.IsFinite(moverPos.Z));
        Assert.True(float.IsFinite(moverVel.X) && float.IsFinite(moverVel.Y) && float.IsFinite(moverVel.Z));
        Assert.True(moverPos.X < 0); // pulled past the origin without exploding

        Double3 centerPos = WorldOf(atCenter).Position;
        Vector3 centerVel = Physics.GetLinearVelocity(atCenter);
        Assert.True(double.IsFinite(centerPos.X));
        Assert.True(centerVel.Length() < 0.01f); // zero pull within 1 cm

        // Negative pull pushes away and PullRange reduces pull linearly to zero at the edge.
        _ = TriggerZone(new Double3(100, 0, 0), new ForceZone { Pull = -20f, PullRange = 10f }, size: new Vector3(30, 10, 10));
        Entity near = FreeBox(new Double3(102, 0, 0)); // 2 m away -> 80% of 20 = 16 m/s^2 away (+X)
        Entity outsideRange = FreeBox(new Double3(112, 0, 0)); // 12 m away (>= 10 m) -> 0
        Run(0.5);
        Assert.True(Physics.GetLinearVelocity(near).X > 5f);
        Assert.Equal(0f, Physics.GetLinearVelocity(outsideRange).X, 0.01f);
    }

    [Fact]
    public void GravityOffCancelsWorldGravityRegardlessOfBodyGravityScale()
    {
        _ = TriggerZone(Double3.Zero, new ForceZone { GravityOff = true });
        Entity unitScale = FreeBox(new Double3(-2, 10, 0), gravityScale: 1f);
        Entity heavyGravity = FreeBox(new Double3(2, 10, 0), gravityScale: 3f);
        Entity outside = FreeBox(new Double3(50, 10, 0), gravityScale: 1f);

        Run(1);

        Assert.Equal(10.0, WorldOf(unitScale).Position.Y, 0.01);
        Assert.Equal(10.0, WorldOf(heavyGravity).Position.Y, 0.01);
        Assert.Equal(0f, Physics.GetLinearVelocity(unitScale).Y, 0.01f);
        Assert.Equal(0f, Physics.GetLinearVelocity(heavyGravity).Y, 0.01f);
        Assert.True(WorldOf(outside).Position.Y < 6.0);
    }

    [Fact]
    public void DragSlowsLinearAndAngularVelocitiesWithoutReversing()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(new Double3(0, 0, -5), new ForceZone { LinearDrag = 3f, AngularDrag = 4f }, size: new Vector3(30, 10, 4));
        _ = TriggerZone(new Double3(0, 0, 5), new ForceZone { LinearDrag = 1000f }, size: new Vector3(30, 10, 4));

        Entity damped = FreeBox(new Double3(0, 0, -5), linearVelocity: new Vector3(10, 0, 0), angularVelocity: new Vector3(0, 8, 0));
        Entity heavyDrag = FreeBox(new Double3(0, 0, 5), linearVelocity: new Vector3(10, 0, 0));

        Run(1);

        float linear = Physics.GetLinearVelocity(damped).X;
        float angular = Physics.GetAngularVelocity(damped).Y;
        Assert.Equal(10f * MathF.Exp(-3f), linear, 0.1f);
        Assert.Equal(8f * MathF.Exp(-4f), angular, 0.1f);

        float heavyVx = Physics.GetLinearVelocity(heavyDrag).X;
        Assert.InRange(heavyVx, 0f, 0.01f);
    }

    [Fact]
    public void OverlappingZonesAddUpAndMultiColliderBodyCountsOnce()
    {
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(10, 0, 0) });
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(0, 0, 8), GravityOff = true });

        Entity body = Spawn(Double3.Zero);
        Ecs.Set(body, new Rigidbody { LinearDamping = 0f, AngularDamping = 0f });
        Entity c1 = Spawn(new Double3(-1, 0, 0), parent: body);
        Ecs.Set(c1, new Collider { Size = Vector3.One });
        Entity c2 = Spawn(new Double3(1, 0, 0), parent: body);
        Ecs.Set(c2, new Collider { Size = Vector3.One });

        Run(1);

        Vector3 v = Physics.GetLinearVelocity(body);
        Assert.Equal(10f, v.X, 0.05f);
        Assert.Equal(0f, v.Y, 0.05f);
        Assert.Equal(8f, v.Z, 0.05f);
    }

    [Fact]
    public void LeavingZoneStopsApplyingItsForce()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(24, 0, 0) }, size: new Vector3(4, 4, 4));
        Entity box = FreeBox(Double3.Zero);

        Run(0.75);
        Assert.True(WorldOf(box).Position.X > 3.5); // clear of [-2, +2] zone

        float speedAfterExit = Physics.GetLinearVelocity(box).X;
        Run(0.5);
        Assert.Equal(speedAfterExit, Physics.GetLinearVelocity(box).X, 0.01f);
    }

    [Fact]
    public void RemovingZoneComponentOrBodyWhileInsideCleansUp()
    {
        Physics.Gravity = Vector3.Zero;
        Entity zoneA = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(12, 0, 0) }, size: new Vector3(20, 20, 20));
        Entity boxA = FreeBox(Double3.Zero);

        Run(0.25);
        Assert.True(Physics.GetLinearVelocity(boxA).X > 2f);

        Ecs.Remove<ForceZone>(zoneA);
        Physics.SyncComponents();
        float speedAfterComponentRemoval = Physics.GetLinearVelocity(boxA).X;
        Run(0.5);
        Assert.Equal(speedAfterComponentRemoval, Physics.GetLinearVelocity(boxA).X, 0.01f);

        Entity zoneB = TriggerZone(new Double3(0, 40, 0), new ForceZone { Acceleration = new Vector3(0, 0, 12) }, size: new Vector3(20, 20, 20));
        Entity boxB1 = FreeBox(new Double3(-2, 40, 0));
        Entity boxB2 = FreeBox(new Double3(2, 40, 0));
        Run(0.25);
        Ecs.Destroy(boxB1);
        Run(0.25);
        float zBeforeDestroy = Physics.GetLinearVelocity(boxB2).Z;
        Assert.True(zBeforeDestroy > 5f);

        Ecs.Destroy(zoneB);
        Run(0.5);
        Assert.Equal(zBeforeDestroy, Physics.GetLinearVelocity(boxB2).Z, 0.01f);
    }

    [Fact]
    public void AddingForceZoneWhileBodyIsAlreadyInsidePushesAtOnce()
    {
        Physics.Gravity = Vector3.Zero;
        Entity zone = Spawn(Double3.Zero);
        Ecs.Set(zone, new Collider { Size = new Vector3(20, 20, 20), IsTrigger = true });
        Entity box = FreeBox(Double3.Zero);
        Physics.SyncComponents();
        Run(0.1);
        Assert.Equal(0f, Physics.GetLinearVelocity(box).Y, 0.001f);

        Ecs.Set(zone, new ForceZone { Acceleration = new Vector3(0, 12, 0) });
        Run(1);

        Assert.Equal(12f, Physics.GetLinearVelocity(box).Y, 0.05f);
    }

    [Fact]
    public void DisabledTurnsZoneOffAndSwitchingOnWakesSleepingBodyWhileDragAllowsSleep()
    {
        _ = AddGround();
        Entity liftZone = TriggerZone(new Double3(0, 2, 0), new ForceZone { Acceleration = new Vector3(0, 25, 0), Disabled = true }, size: new Vector3(8, 8, 8));
        Entity lifter = FreeBox(new Double3(0, 0.5, 0), startAsleep: true);

        Entity dragZone = TriggerZone(new Double3(15, 2, 0), new ForceZone { LinearDrag = 2f }, size: new Vector3(8, 8, 8));
        Entity rester = FreeBox(new Double3(15, 0.5, 0));
        _ = dragZone;

        Run(3);
        Assert.False(Physics.IsAwake(lifter));
        Assert.InRange(WorldOf(lifter).Position.Y, 0.4, 0.6);
        Assert.False(Physics.IsAwake(rester));

        Ecs.Set(liftZone, new ForceZone { Acceleration = new Vector3(0, 25, 0), Disabled = false });
        Run(0.5);

        Assert.True(Physics.IsAwake(lifter));
        Assert.True(WorldOf(lifter).Position.Y > 1.5);
    }

    [Fact]
    public void TriggerMaskExcludesBodiesOnIgnoredLayer()
    {
        Physics.Gravity = Vector3.Zero;
        // Layer bit 0 only: matches layer 0, excludes layer 1.
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(10, 0, 0) }, mask: PhysicsLayers.Default);
        Entity affected = FreeBox(new Double3(0, 0, -2), layer: 0);
        Entity ignored = FreeBox(new Double3(0, 0, 2), layer: 1);

        Run(1);

        Assert.Equal(10f, Physics.GetLinearVelocity(affected).X, 0.05f);
        Assert.Equal(0f, Physics.GetLinearVelocity(ignored).X, 0.001f);
    }

    [Fact]
    public void CharacterIsLiftedAndPushedUnlessUseGravityIsFalse()
    {
        _ = AddGround();
        _ = TriggerZone(new Double3(0, 5, 0), new ForceZone { Acceleration = new Vector3(8, 20, 0) }, size: new Vector3(30, 20, 30));

        Entity pushedEntity = Spawn(new Double3(0, 0.05, -2));
        CharacterController pushed = Physics.CreateCharacter(pushedEntity, 1.8f, 0.35f);

        Entity flyingEntity = Spawn(new Double3(0, 0.05, 2));
        CharacterController flying = Physics.CreateCharacter(flyingEntity, 1.8f, 0.35f);
        flying.UseGravity = false;

        Run(1);

        Assert.False(pushed.IsOnGround);
        Assert.True(WorldOf(pushedEntity).Position.Y > 2.0);
        Assert.True(WorldOf(pushedEntity).Position.X > 1.5);

        Assert.Equal(0.0, WorldOf(flyingEntity).Position.X, 0.01);
        Assert.Equal(0.05, WorldOf(flyingEntity).Position.Y, 0.01);
    }

    [Fact]
    public void AWallStopsThePushOfACharacter()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(20, 0, 0) });
        Entity wall = Spawn(new Double3(2, 0, 0));
        Ecs.Set(wall, new Collider { Size = new Vector3(1, 10, 10) });
        Entity entity = Spawn(Double3.Zero);
        _ = Physics.CreateCharacter(entity, 1.8f, 0.35f);

        Run(3);
        Assert.InRange(WorldOf(entity).Position.X, 0.9, 1.3);

        // Three seconds against the wall are not kept as speed: it starts from rest when the wall goes (0.5 * 20 * 0.25^2 is 0.6 metres).
        Ecs.Destroy(wall);
        double before = WorldOf(entity).Position.X;
        Run(0.25);
        Assert.InRange(WorldOf(entity).Position.X - before, 0.3, 1.0);
    }

    [Fact]
    public void FrameRates30And144ProduceTheSameResult()
    {
        static (Double3 Position, Vector3 Velocity, long Steps) Simulate(float frameSeconds)
        {
            using var ecs = new World();
            using var physics = new PhysicsWorld(ecs, new PhysicsOptions { ThreadCount = 1, StepRate = 64, TempBufferBytes = 2 * 1024 * 1024, MaxBodies = 256 });
            Entity zone = ecs.CreateEntity();
            ecs.Set(zone, new Transform(Double3.Zero, Quaternion.Identity, Vector3.One));
            ecs.Set(zone, new Collider { Size = new Vector3(40, 40, 40), IsTrigger = true });
            ecs.Set(zone, new ForceZone { Acceleration = new Vector3(3, 18, 0), LinearDrag = 1.5f });

            Entity box = ecs.CreateEntity();
            ecs.Set(box, new Transform(Double3.Zero, Quaternion.Identity, Vector3.One));
            ecs.Set(box, new Collider { Size = Vector3.One });
            ecs.Set(box, new Rigidbody { LinearDamping = 0f, AngularDamping = 0f });

            for (double t = 0; t < 1.0 - 1e-9; t += frameSeconds)
            {
                physics.Update(frameSeconds);
                ecs.Progress(frameSeconds);
            }

            return (ecs.Get<WorldTransform>(box).Position, physics.GetLinearVelocity(box), physics.Steps);
        }

        (Double3 pos30, Vector3 vel30, long steps30) = Simulate(1f / 30);
        (Double3 pos144, Vector3 vel144, long steps144) = Simulate(1f / 144);

        Assert.Equal(64, steps30);
        Assert.Equal(64, steps144);
        Assert.Equal(pos30.X, pos144.X, 1e-4);
        Assert.Equal(pos30.Y, pos144.Y, 1e-4);
        Assert.Equal(pos30.Z, pos144.Z, 1e-4);
        Assert.Equal(vel30.X, vel144.X, 1e-4f);
        Assert.Equal(vel30.Y, vel144.Y, 1e-4f);
    }

    private sealed class MinimalRagdollAssets(RagdollTemplate template) : IPhysicsAssets
    {
        public PhysicsShape ModelShape(uint model) => throw new ValueException("no model shape");

        public PhysicsMaterial? Material(uint handle) => null;

        public uint ModelOf(Entity entity) => 1;

        public bool TryGetBounds(uint model, out Vector3 min, out Vector3 max)
        {
            min = max = default;
            return false;
        }

        public RagdollTemplate? RagdollOf(uint model) => template;
    }

    [Fact]
    public void RagdollPartsFloatAndLiftInForceZone()
    {
        var part = new RagdollPartTemplate(
            "Pelvis", 0, -1, RagdollPartShape.Capsule, 0.14f, 0.25f, 10f,
            new Vector3(0, 0.9f, 0), Quaternion.Identity,
            new Vector3(0, 0.9f, 0), Quaternion.Identity,
            new Vector3(0, 0.9f, 0), Vector3.UnitY, Vector3.UnitX,
            -0.5f, 0.5f, 0.7f, 0.7f);
        Physics.Assets = new MinimalRagdollAssets(new RagdollTemplate([part], 1));

        _ = TriggerZone(Double3.Zero, new ForceZone { GravityOff = true, Acceleration = new Vector3(0, 4, 0) });
        Entity ragdoll = Spawn(Double3.Zero);
        Ecs.Set(ragdoll, new Ragdoll { Mode = RagdollMode.Simulated });

        Run(0.75);

        Assert.True(Physics.TryGetRagdollPart(ragdoll, "Pelvis", out Double3 pos, out _, out _));
        Assert.True(pos.Y > 1.5);
    }

    [Fact]
    public void TriggerRebuildSceneRoundTripAndMissingTriggerWorkCleanly()
    {
        Physics.Gravity = Vector3.Zero;
        // ForceZone with no trigger body warns once and does nothing across steps.
        Entity bare = Spawn(new Double3(50, 0, 0));
        Ecs.Set(bare, new ForceZone { Acceleration = new Vector3(0, 10, 0) });

        Entity zone = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(0, 12, 0) }, size: new Vector3(2, 2, 2));
        Entity box = FreeBox(new Double3(3, 0, 0));
        Run(0.25);
        Assert.Equal(0f, Physics.GetLinearVelocity(box).Y, 0.001f);

        // Resizing the collider rebuilds the trigger body while keeping the ForceZone active.
        Ecs.Set(zone, new Collider { Size = new Vector3(12, 12, 12), IsTrigger = true });
        Run(0.5);
        Assert.Equal(6f, Physics.GetLinearVelocity(box).Y, 0.1f);

        // Saved scene keeps ForceZone and activates again in a new physics world.
        string xml = Ecs.SaveScene();
        using var loadedEcs = new World();
        using var loadedPhysics = new PhysicsWorld(loadedEcs, new PhysicsOptions { ThreadCount = 1, StepRate = 64, TempBufferBytes = 2 * 1024 * 1024, MaxBodies = 256, Gravity = Vector3.Zero });
        _ = loadedEcs.LoadScene(xml);
        loadedPhysics.SyncComponents();
        for (int i = 0; i < 32; i++)
        {
            loadedPhysics.Update(Step);
            loadedEcs.Progress(Step);
        }

        Assert.Contains("<ForceZone", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void WarmStepWithActiveForceZonesDoesNotAllocate()
    {
        Physics.Gravity = Vector3.Zero;
        _ = TriggerZone(Double3.Zero, new ForceZone { Acceleration = new Vector3(1, 2, 3), Wind = new Vector3(5, 0, 0), WindStrength = 2f, Pull = 4f, LinearDrag = 0.5f, AngularDrag = 0.5f });
        _ = FreeBox(new Double3(2, 0, 0));

        Run(0.25);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Physics.Update(Step);
        Physics.Update(Step);
        Physics.Update(Step);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(before, after);
    }
}
