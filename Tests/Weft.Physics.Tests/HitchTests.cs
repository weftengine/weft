using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>The hitch scenarios: a truck with a mounted attachment (lifted, driven, lowered, detached) and one pulling a trailer on a drawbar through a turn.</summary>
public class HitchTests : VehicleFixture
{
    private Vehicle Truck(Double3 at, out Entity entity)
    {
        entity = Chassis(at, 6000, new Vector3(1, 0.6f, 2), 1.3f, new Vector3(0, 0.9f, 0.5f));
        var wheels = new List<WheelDesc>();
        foreach ((float z, float r, float steer, float share) in new[] { (2.2f, 0.55f, 35f, 0.513f), (-0.2f, 0.8f, 0f, 1.579f) })
        {
            foreach (float x in new[] { 0.95f, -0.95f })
            {
                wheels.Add(new WheelDesc { Position = new Vector3(x, r, z), Radius = r, Powered = true, MaxSteerAngle = steer, TorqueShare = share });
            }
        }

        Vehicle vehicle = Physics.CreateVehicle(entity, new VehicleDesc { Wheels = [.. wheels], EngineMaxTorque = 2500 });
        (vehicle.DriveRatio, vehicle.Clutch) = (12, 1);
        return vehicle;
    }

    private Entity Attachment(Double3 at, float mass, Vector3 size)
    {
        Entity entity = Spawn(at);
        PhysicsShape shape = PhysicsShape.Offset(PhysicsShape.Box(size / 2), new Vector3(0, size.Y / 2, 0), Quaternion.Identity);
        Physics.AddBody(entity, new BodyDesc { Shape = shape, Mass = mass });
        return entity;
    }

    private Entity HitchEntity(Entity truck, Vector3 at) => Spawn((Double3)at, parent: truck);

    [Theory]
    [InlineData(RigidbodyMotion.Dynamic)]
    [InlineData(RigidbodyMotion.Kinematic)]
    public void ARigidbodyIsMountedAndIsItsComponentsAgainWhenItIsReleased(RigidbodyMotion motion)
    {
        AddGround();
        Truck(new Double3(0, 0.2, 0), out Entity truckEntity);
        Hitch rear = Physics.CreateHitch(HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f)), HitchKind.Mount);
        Entity blade = Spawn(new Double3(0, 0.5, -3));
        Ecs.Set(blade, new Rigidbody { Motion = motion, Mass = 300 });
        Ecs.Set(blade, new Collider { Shape = ColliderShape.Box, Size = new Vector3(3, 0.6f, 1.2f) });
        Entity probe = Spawn(new Double3(0, 0, -1), parent: blade);
        Ecs.Set(probe, new Collider { Shape = ColliderShape.Sphere, Radius = 0.3f, IsTrigger = true });
        Run(0.1);
        Assert.Equal(2, Physics.AuthoredBodyCount);

        Assert.True(rear.Attach(blade, new Vector3(0, 0.3f, 0.6f), Quaternion.Identity));
        Run(0.5);
        Assert.False(Physics.HasBody(blade)); // its shape is the truck's: not a second one in the same place
        Assert.True(Physics.HasBody(probe));
        Assert.Equal(motion == RigidbodyMotion.Dynamic ? 6300 : 6000, Physics.GetMass(truckEntity), 1f);

        rear.Detach();
        Run(0.1);
        Assert.True(Physics.HasBody(blade));
        Assert.Equal(2, Physics.AuthoredBodyCount);
        Assert.Equal(6000f, Physics.GetMass(truckEntity), 1f);

        // The components are what the body follows again.
        Ecs.Set(blade, new Rigidbody { Motion = RigidbodyMotion.Dynamic, Mass = 450 });
        Run(0.1);
        Assert.Equal(450f, Physics.GetMass(blade), 0.5f);
        Ecs.Remove<Rigidbody>(blade);
        Ecs.Remove<Collider>(blade);
        Run(0.1);
        Assert.False(Physics.HasBody(blade));
    }

    [Fact]
    public void TheWorldGoesWithAMountedAttachmentWhicheverOfTheTwoWorldsIsFirst()
    {
        Truck(new Double3(0, 0.2, 0), out Entity truckEntity);
        Hitch rear = Physics.CreateHitch(HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f)), HitchKind.Mount);
        Assert.True(rear.Attach(Attachment(new Double3(0, 0.5, -3), 300, Vector3.One), Vector3.Zero, Quaternion.Identity));

        Ecs.Dispose();
        Physics.Dispose();

        Assert.True(rear.IsDestroyed);
        Assert.Throws<ObjectDisposedException>(() => Physics.Gravity);
        Assert.Throws<ObjectDisposedException>(() => Physics.Gravity = Vector3.Zero);
        Assert.Throws<ObjectDisposedException>(() => Physics.ConstraintCount);
    }

    [Fact]
    public void AMeshCannotBeMountedBecauseItWouldBeAPartOfADynamicBody()
    {
        Truck(new Double3(0, 0.2, 0), out Entity truckEntity);
        Hitch rear = Physics.CreateHitch(HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f)), HitchKind.Mount);
        PhysicsShape mesh = PhysicsShape.Mesh([new Vector3(-1, 0, -1), new Vector3(1, 0, -1), new Vector3(0, 0, 1)], [0, 1, 2]);
        Entity blade = Spawn(new Double3(0, 0.5, -3));
        Physics.AddBody(blade, new BodyDesc { Shape = PhysicsShape.Scaled(mesh, new Vector3(2)), Motion = MotionKind.Kinematic });

        Assert.Throws<ValueException>(() => rear.Attach(blade, Vector3.Zero, Quaternion.Identity));
        Assert.True(Physics.HasBody(blade));
        Assert.False(rear.IsAttached);
    }

    [Fact]
    public void AMountedAttachmentIsLiftedRidesOnTheHitchAndGoesFreeAgain()
    {
        AddGround();
        Vehicle truck = Truck(new Double3(-20, 0.2, 0), out Entity truckEntity);
        Entity hitchEntity = HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f));
        Hitch rear = Physics.CreateHitch(hitchEntity, HitchKind.Mount);
        Entity attachment = Attachment(new Double3(-20, 0.5, -3), 1200, new Vector3(3, 0.6f, 1.2f));
        Run(0.1);

        float mass = Physics.GetMass(truckEntity);
        Assert.Equal(6000f, mass, 1f);
        Assert.True(rear.Attach(attachment, new Vector3(0, 0.3f, 0.6f), Quaternion.Identity), "the attachment mounts");
        Assert.Equal(mass + 1200, Physics.GetMass(truckEntity), 1f); // its mass goes on the truck
        Assert.False(Physics.HasBody(attachment)); // its shape is the truck's now
        Assert.Equal(truckEntity, Ecs.GetParent(hitchEntity));
        Assert.Equal(hitchEntity, Ecs.GetParent(attachment));
        Assert.True(rear.IsAttached);
        Entity other = Attachment(new Double3(-30, 0.5, 0), 100, new Vector3(1, 0.5f, 1));
        Assert.False(rear.Attach(other, Vector3.Zero, Quaternion.Identity), "a hitch holds one body");
        Run(1.5);

        // Lift: moving the hitch entity moves the attachment.
        double before = WorldOf(attachment).Position.Y;
        Ecs.Ensure<Transform>(hitchEntity).Position = new Double3(0, 1.0, -1.4);
        Run(0.1);
        double rise = WorldOf(attachment).Position.Y - before;
        Assert.True(rise > 0.35, $"lifting the hitch lifts the attachment ({rise} m)");

        // Drive with it raised: it rides on the hitch, and the truck still drives.
        truck.Forward = 0.7f;
        Run(4);
        Trs hitchWorld = Ecs.ComputeWorldTransform(hitchEntity);
        Trs attachmentWorld = Ecs.ComputeWorldTransform(attachment);
        Double3 attachPoint = attachmentWorld.TransformPoint(new Vector3(0, 0.3f, 0.6f));
        Assert.True(Double3.Distance(attachPoint, hitchWorld.Position) < 0.01, "the attachment rides on the hitch");
        Assert.True(truck.SpeedKmh > 5, $"the truck drives with it ({truck.SpeedKmh} km/h)");

        // Stop, lower and detach: the attachment stands on the ground on its own.
        (truck.Forward, truck.Brake) = (0, 1);
        Run(2);
        Ecs.Ensure<Transform>(hitchEntity).Position = new Double3(0, 0.3, -1.4);
        Run(0.1);
        rear.Detach();
        Assert.False(rear.IsAttached);
        Assert.Equal(mass, Physics.GetMass(truckEntity), 1f); // the mass is the truck's again
        Assert.True(Physics.HasBody(attachment));
        Assert.Equal(0ul, Ecs.GetParent(attachment).Id); // a root again
        Run(2.5);
        double y = WorldOf(attachment).Position.Y;
        Assert.InRange(y, -0.1, 0.1);
        Assert.True(Physics.GetLinearVelocity(attachment).Length() < 0.1f, "and stays there");
    }

    [Fact]
    public void ATruckWithAnAttachmentKeepsItsShapeAndGetsItBack()
    {
        AddGround();
        Truck(new Double3(0, 0.2, 0), out Entity truckEntity);
        Entity hitchEntity = HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f));
        Hitch hitch = Physics.CreateHitch(hitchEntity, HitchKind.Mount);
        Entity attachment = Attachment(new Double3(0, 0.5, -3), 500, new Vector3(2, 0.5f, 1));
        Run(0.2);

        Assert.True(hitch.Attach(attachment, new Vector3(0, 0.25f, 0.5f), Quaternion.Identity));
        Run(0.5);
        hitch.Detach();
        Run(0.5);

        // Attached and detached twice: nothing leaks and the bodies behave.
        Assert.True(hitch.Attach(attachment, new Vector3(0, 0.25f, 0.5f), Quaternion.Identity));
        Assert.Equal(6500f, Physics.GetMass(truckEntity), 1f);
        hitch.Detach();
        Assert.Equal(6000f, Physics.GetMass(truckEntity), 1f);
        Assert.Equal(3, Physics.BodyCount); // ground, truck and the attachment, which has its body again
    }

    [Fact]
    public void AHitchThatIsNowhereMovesNothing()
    {
        AddGround();
        Truck(new Double3(0, 0.2, 0), out Entity truckEntity);
        Entity hitchEntity = HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f));
        Hitch hitch = Physics.CreateHitch(hitchEntity, HitchKind.Mount);
        Entity attachment = Attachment(new Double3(0, 0.5, -3), 300, new Vector3(1, 0.5f, 1));
        Assert.Throws<ValueException>(() => hitch.Attach(attachment, new Vector3(0, float.NaN, 0), Quaternion.Identity));
        Assert.False(hitch.IsAttached);
        Assert.True(Physics.HasBody(attachment));

        Assert.True(hitch.Attach(attachment, Vector3.Zero, Quaternion.Identity));
        Ecs.Set(hitchEntity, Transform.At(new Double3(double.NaN, 0, 0)));
        Run(0.5);
        Assert.True(double.IsFinite(WorldOf(truckEntity).Position.Y));
        Assert.Equal(6300f, Physics.GetMass(truckEntity), 1f);
    }

    [Fact]
    public void ADestroyedAttachmentOrTruckLetsGo()
    {
        AddGround();
        Truck(new Double3(0, 0.2, 0), out Entity truckEntity);
        Entity hitchEntity = HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f));
        Hitch hitch = Physics.CreateHitch(hitchEntity, HitchKind.Mount);
        Entity first = Attachment(new Double3(0, 0.5, -3), 300, new Vector3(1, 0.5f, 1));
        Assert.True(hitch.Attach(first, Vector3.Zero, Quaternion.Identity));
        Run(0.3);

        Ecs.Destroy(first); // gone while mounted
        Run(0.2);

        Assert.False(hitch.IsAttached);
        Assert.Equal(6000f, Physics.GetMass(truckEntity), 1f);

        Entity second = Attachment(new Double3(0, 0.5, -3), 300, new Vector3(1, 0.5f, 1));
        Assert.True(hitch.Attach(second, Vector3.Zero, Quaternion.Identity));
        Physics.RemoveBody(truckEntity); // the truck loses its body: the attachment gets its own back
        Run(0.2);
        Assert.False(hitch.IsAttached);
        Assert.True(Physics.HasBody(second));
        Assert.Equal(0ul, Ecs.GetParent(second).Id);

        // Destroying the truck's entity destroys what hangs under it, the hitched attachment's entity too (it is a child of the hitch entity).
        Truck(new Double3(30, 0.2, 0), out Entity other);
        Hitch otherHitch = Physics.CreateHitch(HitchEntity(other, new Vector3(0, 0.6f, -1.4f)), HitchKind.Mount);
        Entity third = Attachment(new Double3(30, 0.5, -3), 300, new Vector3(1, 0.5f, 1));
        Assert.True(otherHitch.Attach(third, Vector3.Zero, Quaternion.Identity));
        Ecs.Destroy(other);
        Run(0.2);
        Assert.False(otherHitch.IsAttached);
        Assert.False(Ecs.IsAlive(third));
    }

    [Fact]
    public void ATrailerFollowsThroughATurnOnItsDrawbar()
    {
        AddGround();
        Vehicle truck = Truck(new Double3(20, 0.2, 0), out Entity truckEntity);
        Entity drawbarEntity = HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.5f));
        Hitch drawbar = Physics.CreateHitch(drawbarEntity, HitchKind.Trailer);

        Entity trailerEntity = Chassis(new Double3(20, 0.2, -6.5), 4000, new Vector3(1.15f, 0.6f, 2.5f), 1.5f);
        Vehicle trailer = Physics.CreateVehicle(trailerEntity, new VehicleDesc { Wheels = [Wheel(1, 0.55f, 0, false, radius: 0.55f), Wheel(-1, 0.55f, 0, false, radius: 0.55f)] });
        Run(0.1);

        Assert.True(drawbar.Attach(trailerEntity, new Vector3(0, 0.4f, 2.8f), Quaternion.Identity), "the trailer hitches");
        Run(1.5);
        truck.Forward = 0.7f;
        Run(4);

        // The trailer follows through a turn.
        truck.Steering = 0.5f;
        double worst = 0;
        float lowest = 1;
        for (double t = 0; t < 5; t += Step)
        {
            Physics.Update(Step);
            Ecs.Progress(Step);
            (Double3 truckPosition, Quaternion truckRotation) = Physics.Pose(truckEntity);
            (Double3 trailerPosition, Quaternion trailerRotation) = Physics.Pose(trailerEntity);
            Double3 hitchPoint = truckPosition + Vector3.Transform(new Vector3(0, 0.6f, -1.5f), truckRotation);
            Double3 trailerPoint = trailerPosition + Vector3.Transform(new Vector3(0, 0.4f, 2.8f), trailerRotation);
            worst = Math.Max(worst, Double3.Distance(hitchPoint, trailerPoint));
            lowest = Math.Min(lowest, Vector3.Transform(Vector3.UnitY, trailerRotation).Y);
        }

        Assert.True(worst < 0.05, $"the drawbar holds through the turn ({worst} m apart at most)");
        Assert.True(lowest > 0.95f, $"the trailer stays upright ({lowest})");
        Assert.True(truck.SpeedKmh > 3, $"{truck.SpeedKmh} km/h");

        // Detached, the joint is gone and the trailer is free: pushed, it rolls away from where the truck stands.
        (truck.Forward, truck.Steering, truck.Brake) = (0, 0, 1);
        drawbar.Detach();
        Assert.False(drawbar.IsAttached);
        Physics.SetLinearVelocity(trailerEntity, Vector3.Transform(new Vector3(0, 0, -3), Physics.Pose(trailerEntity).Rotation));
        Run(1);
        Assert.True(Double3.Distance(Physics.Pose(trailerEntity).Position, Physics.Pose(truckEntity).Position) > 8, "the trailer left");
        Assert.True(trailer.IsReady);
    }

    [Fact]
    public void AHitchChecksWhatItIsGiven()
    {
        AddGround();
        Truck(new Double3(0, 0.2, 0), out Entity truckEntity);
        Entity loose = Spawn(Double3.Zero);
        Assert.Throws<ValueException>(() => Physics.CreateHitch(loose, HitchKind.Mount)); // not under a body
        Entity hitchEntity = HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f));
        Hitch hitch = Physics.CreateHitch(hitchEntity, HitchKind.Mount);
        Assert.Throws<ValueException>(() => hitch.Attach(Spawn(Double3.Zero), Vector3.Zero, Quaternion.Identity)); // no body
        Assert.Throws<ValueException>(() => hitch.Attach(truckEntity, Vector3.Zero, Quaternion.Identity));       // itself
        Entity wall = AddBox(new Double3(10, 1, 10), motion: MotionKind.Static);
        Assert.Throws<ValueException>(() => hitch.Attach(wall, Vector3.Zero, Quaternion.Identity));                 // static
        hitch.Detach(); // nothing attached: nothing happens
        Assert.False(hitch.IsAttached);
    }

    [Fact]
    public void ADetachedAttachmentGoesOnFromWhereTheVehicleHasItAndIsAwake()
    {
        Physics.Interpolate = true;
        Physics.Gravity = Vector3.Zero;
        Truck(new Double3(0, 5, 0), out Entity truckEntity);
        Entity hitchEntity = HitchEntity(truckEntity, new Vector3(0, 0.6f, -1.4f));
        Hitch hitch = Physics.CreateHitch(hitchEntity, HitchKind.Mount);
        Entity attachment = Spawn(new Double3(0, 5, -3));
        Physics.AddBody(attachment, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Mass = 100, StartAsleep = true });
        Assert.True(hitch.Attach(attachment, new Vector3(0, 0, 0.6f), Quaternion.Identity));
        Physics.SetLinearVelocity(truckEntity, new Vector3(0, 0, 20));
        Run(0.5);
        Physics.Update((float)Step * 0.5f); // half a step: what is shown is behind the bodies

        hitch.Detach();

        Double3 truck = Physics.Pose(truckEntity).Position;
        Assert.Equal(truck.Z - 2, Physics.Pose(attachment).Position.Z, 0.001); // 1.4 behind the truck, and its point 0.6 ahead of its middle
        Assert.True(Physics.IsAwake(attachment));
    }
}
