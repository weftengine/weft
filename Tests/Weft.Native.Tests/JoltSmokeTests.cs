using System;
using System.Collections.Generic;
using Weft.Native.Jolt;
using Xunit;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Native.Tests;

/// <summary>Our C API over Jolt, as the engine drives it: one world, bodies in doubles, and the event queue.</summary>
public unsafe partial class JoltSmokeTests : IDisposable
{
    private const float Step = 1f / 60f;

    private readonly AjWorld* _world;
    private readonly List<nint> _shapes = [];

    public JoltSmokeTests()
    {
        NativeRequirements.Require(typeof(JoltApi).Assembly, "jolt");
        Assert.True(JoltApi.Init());
        _world = NewWorld(threads: 2);
    }

    private static AjWorld* NewWorld(int threads, uint eventCapacity = 64)
    {
        var desc = new AjWorldDesc
        {
            MaxBodies = 1024,
            MaxBodyPairs = 4096,
            MaxContactConstraints = 2048,
            TempBufferBytes = 16 * 1024 * 1024,
            Threads = threads,
            EventCapacity = eventCapacity,
            VelocitySteps = 10,
            PositionSteps = 2,
            Gravity = new AjVec3 { Y = -9.81f },
        };
        AjWorld* world = JoltApi.WorldCreate(&desc);
        Assert.True(world != null);
        return world;
    }

    public void Dispose()
    {
        JoltApi.WorldDestroy(_world);
        foreach (nint shape in _shapes)
        {
            JoltApi.ShapeRelease((AjShape*)shape);
        }

        JoltApi.Shutdown();
        GC.SuppressFinalize(this);
    }

    private AjShape* Own(AjShape* shape)
    {
        Assert.True(shape != null);
        _shapes.Add((nint)shape);
        return shape;
    }

    private AjShape* Sphere(float radius) => Own(JoltApi.ShapeSphere(radius));

    private AjShape* Box(float x, float y, float z) => Own(JoltApi.ShapeBox(new AjVec3 { X = x, Y = y, Z = z }, 0.05f));

    private uint AddBody(AjShape* shape, double x, double y, double z, AjMotionType motion = AjMotionType.Dynamic, bool events = false, float restitution = 0, AjVec3 velocity = default)
    {
        var desc = new AjBodyDesc
        {
            Shape = shape,
            Position = new AjRVec3 { X = x, Y = y, Z = z },
            Rotation = new AjQuat { W = 1 },
            Motion = motion,
            Layers = 1,
            Mask = (uint)JoltApi.LayerBits,
            Friction = 0.2f,
            Restitution = restitution,
            LinearDamping = 0.05f,
            AngularDamping = 0.05f,
            GravityFactor = 1,
            Events = events,
            AllowSleeping = true,
            LinearVelocity = velocity,
        };
        uint id = JoltApi.BodyCreate(_world, &desc);
        Assert.NotEqual(unchecked((uint)JoltApi.InvalidBody), id);
        return id;
    }

    private uint AddGround() => AddBody(Box(100, 1, 100), 0, -1, 0, AjMotionType.Static);

    private void Simulate(int steps, AjWorld* world = null)
    {
        for (int i = 0; i < steps; i++)
        {
            Assert.Equal(0u, JoltApi.WorldUpdate(world == null ? _world : world, Step));
        }
    }

    private AjRVec3 PositionOf(uint body)
    {
        AjRVec3 position;
        AjQuat rotation;
        JoltApi.BodyGetPose(_world, body, &position, &rotation);
        return position;
    }

    [Fact]
    public void PositionsAreDoublesWhateverThePrecisionOfTheWorldsFloats()
    {
        Assert.Equal(24, sizeof(AjRVec3));

        // A billion metres, where a float cannot tell one metre from the next. The ball falls a second under gravity (9.81 m/s², about 4.9 m) and the drop is
        // still seen, so the library is built with JPH_DOUBLE_PRECISION.
        const double Far = 1.0e9;
        uint ball = AddBody(Sphere(0.5f), Far, Far, -Far);

        Simulate(60);

        AjRVec3 position = PositionOf(ball);
        Assert.Equal(Far, position.X);
        Assert.Equal(-Far, position.Z);
        Assert.InRange(Far - position.Y, 4.80, 5.0);
    }

    [Fact]
    public void ABodyComesToRestOnTheGround()
    {
        AddGround();
        uint ball = AddBody(Sphere(0.5f), 0, 3, 0);

        Simulate(240);

        Assert.Equal(0.5, PositionOf(ball).Y, 0.03); // minus the penetration slop
        Assert.False(JoltApi.BodyIsActive(_world, ball)); // it went to sleep
    }

    [Fact]
    public void ContactsOfBodiesThatAskForThemReachTheQueueAfterTheStep()
    {
        uint ground = AddGround();
        uint watched = AddBody(Sphere(0.5f), 0, 2, 0, events: true);
        uint ignored = AddBody(Sphere(0.5f), 10, 2, 0);

        Simulate(120);

        var taken = new List<AjEvent>();
        var buffer = new AjEvent[16];
        fixed (AjEvent* output = buffer)
        {
            uint count;
            while ((count = JoltApi.EventsTake(_world, output, (uint)buffer.Length)) > 0)
            {
                taken.AddRange(buffer.AsSpan(0, (int)count));
            }
        }

        Assert.Equal(0u, JoltApi.EventsDropped(_world));
        Assert.DoesNotContain(taken, e => e.Body1 == ignored || e.Body2 == ignored);

        // A watched body is activated when it is added and deactivated when it comes to rest, and Jolt ends the contacts of a body that goes to sleep, so the removal is the last
        // event of the pair: Activated, ContactAdded, BodyDeactivated, ContactRemoved.
        Assert.Equal([AjEventKind.BodyActivated, AjEventKind.ContactAdded, AjEventKind.BodyDeactivated, AjEventKind.ContactRemoved], taken.ConvertAll(e => (AjEventKind)e.Kind));
        Assert.Equal(watched, taken[0].Body1);
        AjEvent added = taken[1];
        Assert.True((added.Body1 == watched && added.Body2 == ground) || (added.Body1 == ground && added.Body2 == watched));
        Assert.Equal(1.0, Math.Abs(added.Normal.Y), 0.05);
        Assert.InRange(added.Position.Y, -0.1, 0.1); // the point where the ball touches the ground, in doubles
    }

    [Fact]
    public void ALimitedQueueCountsWhatDidNotFit()
    {
        AjWorld* small = NewWorld(threads: 1, eventCapacity: 1);
        try
        {
            AjShape* box = Box(100, 1, 100);
            AjShape* ball = Sphere(0.5f);
            var ground = new AjBodyDesc { Shape = box, Position = new AjRVec3 { Y = -1 }, Rotation = new AjQuat { W = 1 }, Motion = AjMotionType.Static, Layers = 1, Mask = (uint)JoltApi.LayerBits, Friction = 0.2f, GravityFactor = 1, AllowSleeping = true };
            Assert.NotEqual(unchecked((uint)JoltApi.InvalidBody), JoltApi.BodyCreate(small, &ground));
            for (int i = 0; i < 4; i++)
            {
                var desc = new AjBodyDesc { Shape = ball, Position = new AjRVec3 { X = i * 2, Y = 1 }, Rotation = new AjQuat { W = 1 }, Motion = AjMotionType.Dynamic, Layers = 1, Mask = (uint)JoltApi.LayerBits, Friction = 0.2f, GravityFactor = 1, Events = true, AllowSleeping = true };
                Assert.NotEqual(unchecked((uint)JoltApi.InvalidBody), JoltApi.BodyCreate(small, &desc));
            }

            Simulate(60, small);

            Assert.True(JoltApi.EventsDropped(small) > 0);
            Assert.Equal(0u, JoltApi.EventsDropped(small)); // read and cleared
        }
        finally
        {
            JoltApi.WorldDestroy(small);
        }
    }

    [Fact]
    public void BodiesWhosePairIsIgnoredPassThroughEachOtherAndNothingElse()
    {
        AddGround();
        uint lower = AddBody(Sphere(0.5f), 0, 1, 0);
        uint upper = AddBody(Sphere(0.5f), 0, 3, 0);
        uint other = AddBody(Sphere(0.5f), 5, 1, 0);
        uint stacked = AddBody(Sphere(0.5f), 5, 3, 0);
        JoltApi.IgnorePair(_world, lower, upper);

        Simulate(240);

        Assert.Equal(0.5, PositionOf(upper).Y, 0.05);   // fell through its partner and rests on the ground
        Assert.Equal(1.5, PositionOf(stacked).Y, 0.1);   // the pair that is not ignored stacks
        Assert.Equal(0.5, PositionOf(other).Y, 0.05);

        JoltApi.AllowPair(_world, lower, upper);
        JoltApi.BodySetPose(_world, upper, new AjRVec3 { X = 0, Y = 3, Z = 0 }, new AjQuat { W = 1 });
        JoltApi.BodySetLinearVelocity(_world, upper, default);
        Simulate(240);
        Assert.Equal(1.5, PositionOf(upper).Y, 0.1);     // allowed again: it lands on the other body
    }

    [Fact]
    public void LayersDecideWhoCollidesAndSensorsAreNotHit()
    {
        var floor = new AjBodyDesc { Shape = Box(20, 1, 20), Position = new AjRVec3 { Y = -1 }, Rotation = new AjQuat { W = 1 }, Motion = AjMotionType.Static, Layers = 1 << 2, Mask = (uint)JoltApi.LayerBits, Friction = 0.2f, GravityFactor = 1, AllowSleeping = true };
        Assert.NotEqual(unchecked((uint)JoltApi.InvalidBody), JoltApi.BodyCreate(_world, &floor));
        AjShape* ball = Sphere(0.5f);
        uint Add(double x, uint layers, uint mask)
        {
            var desc = new AjBodyDesc { Shape = ball, Position = new AjRVec3 { X = x, Y = 2 }, Rotation = new AjQuat { W = 1 }, Motion = AjMotionType.Dynamic, Layers = layers, Mask = mask, Friction = 0.2f, GravityFactor = 1, AllowSleeping = true };
            return JoltApi.BodyCreate(_world, &desc);
        }

        uint solid = Add(0, 1 << 0, 1 << 2);
        uint ghost = Add(5, 1 << 0, 1 << 3);

        Simulate(180);

        Assert.Equal(0.5, PositionOf(solid).Y, 0.03);
        Assert.True(PositionOf(ghost).Y < -5, "its mask does not hold the floor's layer");

        AjRayHit hit;
        Assert.True(JoltApi.Raycast(_world, new AjRVec3 { Y = 5 }, new AjVec3 { Y = -10 }, 1 << 2, unchecked((uint)JoltApi.InvalidBody), &hit));
        Assert.Equal(0.5f, hit.Fraction, 0.02f); // the floor's top is at y = 0, halfway along the ray
        Assert.Equal(1f, hit.Normal.Y, 0.01f);
        Assert.False(JoltApi.Raycast(_world, new AjRVec3 { Y = 5 }, new AjVec3 { Y = -10 }, 1 << 3, unchecked((uint)JoltApi.InvalidBody), &hit));
    }

    [Fact]
    public void ASimulationIsTheSameEveryTimeAndOnEveryPlatform()
    {
        // JPH_CROSS_PLATFORM_DETERMINISTIC: bodies that bounce, slide and collide with each other give bit-identical results on every OS, compiler and instruction
        // set, so this hash is a constant. If it changes, the physics changed: check why before updating it.
        AddGround();
        for (int i = 0; i < 12; i++)
        {
            AjShape* shape = i % 2 == 0 ? Sphere(0.4f) : Box(0.4f, 0.3f, 0.5f);
            AddBody(shape, (i % 4 * 0.7) - 1, 1 + (i * 0.9), (i % 3) * 0.6, restitution: 0.4f, velocity: new AjVec3 { X = (i % 5) - 2, Z = 1 - (i % 3) });
        }

        Simulate(300);

        ulong hash = 14695981039346656037UL;
        for (uint id = 0; id < 13; id++)
        {
            AjRVec3 position = PositionOf(id);
            foreach (double v in new[] { position.X, position.Y, position.Z })
            {
                hash = (hash ^ (ulong)BitConverter.DoubleToInt64Bits(v)) * 1099511628211UL;
            }
        }

        Assert.Equal(ExpectedHash, hash);
    }

    [Fact]
    public void AVehicleAndAJointAreTheSameOnEveryPlatform()
    {
        // The same for what the bodies above do not reach: the engine, tires and suspension of a vehicle, the limits of a joint, friction that turns, and convex hulls. A compiler that fuses a multiplication
        // and an addition where the others do not gives another number here.
        AddGround();
        uint car = AddBody(Box(0.9f, 0.4f, 2f), 0, 1.2, 0);
        AjWheelDesc* wheels = stackalloc AjWheelDesc[4];
        for (int i = 0; i < 4; i++)
        {
            wheels[i] = new AjWheelDesc
            {
                Position = V(i % 2 == 0 ? 0.8f : -0.8f, -0.1f, i < 2 ? 1.4f : -1.4f), Radius = 0.35f, Width = 0.2f, SuspensionMaxLength = 0.3f, SpringFrequency = 1.7f, SpringDamping = 0.6f,
                MaxSteer = i < 2 ? 0.5f : 0f, MaxBrakeTorque = 900, MaxHandbrakeTorque = 1500, Inertia = 1.3f, Friction = 0.9f,
            };
        }

        AjDifferentialDesc differential = new() { LeftWheel = 2, RightWheel = 3, Ratio = 3.42f, EngineTorqueRatio = 1 };
        var desc = new AjVehicleDesc { Wheels = wheels, WheelCount = 4, MaxPitchRollRadians = 1.1f, EngineMaxTorque = 420, EngineMinRpm = 900, EngineMaxRpm = 6100, EngineInertia = 0.45f, ClutchStrength = 11, Differentials = &differential, DifferentialCount = 1 };
        for (int i = 0; i < 17; i++)
        {
            desc.TorqueCurve[i] = 0.7f + (i * 0.019f);
        }

        AjVehicle* vehicle = JoltApi.VehicleCreate(_world, car, &desc);
        Assert.True(vehicle != null);

        // Three links of a chain, held by swing-twist joints with narrow limits, swing over the road and are hit by nothing.
        var joints = new List<nint>();
        uint above = unchecked((uint)JoltApi.InvalidBody);
        for (int i = 0; i < 3; i++)
        {
            uint link = AddBody(Box(0.5f, 0.1f, 0.15f), 10.5 + i, 6, 3, velocity: V(0.3f, 0, 1.7f + i));
            var at = new AjRVec3 { X = 10 + i, Y = 6, Z = 3 };
            var joint = new AjConstraintDesc
            {
                Kind = (int)AjConstraintKind.SwingTwist, BodyA = above, BodyB = link, PositionA = at, PositionB = at, AxisXA = V(1, 0, 0), AxisYA = V(0, 1, 0), AxisXB = V(1, 0, 0), AxisYB = V(0, 1, 0),
                Limits = new AjConstraintLimits { Min = -0.35f, Max = 0.4f, SwingNormal = 0.9f, SwingPlane = 0.7f },
            };
            joints.Add((nint)JoltApi.ConstraintCreate(_world, &joint));
            Assert.NotEqual(0, joints[^1]);
            above = link;
        }

        JoltApi.VehicleSetGearbox(vehicle, 2.66f, 1);
        for (int step = 0; step < 360; step++)
        {
            float steer = ((step / 60 % 3) - 1) * 0.31f;
            JoltApi.VehicleSetWheelSteer(vehicle, 0, steer);
            JoltApi.VehicleSetWheelSteer(vehicle, 1, steer);
            JoltApi.VehicleDriveWheeled(vehicle, step < 260 ? 0.85f : 0, step < 260 ? 0 : 0.4f, 0);
            Simulate(1);
        }

        Assert.True(Math.Abs(PositionOf(car).Z) > 5, "the car did not drive");
        ulong hash = 14695981039346656037UL;
        void Add(double v) => hash = (hash ^ (ulong)BitConverter.DoubleToInt64Bits(v)) * 1099511628211UL;
        for (uint id = 1; id < 5; id++)
        {
            AjRVec3 position;
            AjQuat rotation;
            JoltApi.BodyGetPose(_world, id, &position, &rotation);
            Array.ForEach([position.X, position.Y, position.Z, rotation.X, rotation.Y, rotation.Z, rotation.W], Add);
        }

        Add(JoltApi.VehicleGetEngineRpm(vehicle));
        for (uint i = 0; i < 4; i++)
        {
            AjWheelState wheel;
            Assert.True(JoltApi.VehicleGetWheelState(vehicle, i, &wheel));
            Array.ForEach([wheel.AngularVelocity, wheel.SuspensionLength, wheel.SuspensionLambda], v => Add(v));
        }

        foreach (nint joint in joints)
        {
            AjConstraintState state;
            Assert.True(JoltApi.ConstraintGetState((AjConstraint*)joint, &state));
            Array.ForEach([state.Velocity, state.PositionImpulse, state.RotationImpulse], v => Add(v)); // not the angle: it is read with the system's atan2
        }

        JoltApi.VehicleDestroy(vehicle);
        Assert.Equal(ExpectedVehicleHash, hash);
    }

    private uint AddStatic(AjShape* shape, AjRVec3 position, AjQuat rotation)
    {
        var desc = new AjBodyDesc { Shape = shape, Position = position, Rotation = rotation, Motion = AjMotionType.Static, Layers = 1, Mask = (uint)JoltApi.LayerBits, Friction = 0.2f, GravityFactor = 1, AllowSleeping = true };
        uint id = JoltApi.BodyCreate(_world, &desc);
        Assert.NotEqual(unchecked((uint)JoltApi.InvalidBody), id);
        return id;
    }

    // The two-call form: size with capacity 0, then fill.
    private AjVec3[] TrianglesOf(uint body, AjRVec3 origin, AjVec3 min, AjVec3 max)
    {
        uint count = JoltApi.BodyGetTriangles(_world, body, origin, min, max, null, 0);
        var vertices = new AjVec3[count * 3];
        fixed (AjVec3* data = vertices)
        {
            Assert.Equal(count, JoltApi.BodyGetTriangles(_world, body, origin, min, max, data, count));
        }

        return vertices;
    }

    private static AjVec3 V(float x, float y, float z) => new() { X = x, Y = y, Z = z };

    private static (float[] Min, float[] Max) Bounds(AjVec3[] vertices)
    {
        float[] min = [float.MaxValue, float.MaxValue, float.MaxValue];
        float[] max = [float.MinValue, float.MinValue, float.MinValue];
        foreach (AjVec3 v in vertices)
        {
            float[] p = [v.X, v.Y, v.Z];
            for (int i = 0; i < 3; i++)
            {
                min[i] = Math.Min(min[i], p[i]);
                max[i] = Math.Max(max[i], p[i]);
            }
        }

        return (min, max);
    }

    // The sum of the triangles' areas and the outward check: each normal points away from the centre.
    private static void AssertClosedBox(AjVec3[] vertices, AjVec3 centre, float surfaceArea)
    {
        float area = 0;
        for (int t = 0; t < vertices.Length; t += 3)
        {
            var a = vertices[t];
            var b = vertices[t + 1];
            var c = vertices[t + 2];
            var e0 = new System.Numerics.Vector3(b.X - a.X, b.Y - a.Y, b.Z - a.Z);
            var e1 = new System.Numerics.Vector3(c.X - a.X, c.Y - a.Y, c.Z - a.Z);
            var normal = System.Numerics.Vector3.Cross(e0, e1);
            area += normal.Length() / 2;
            var toTriangle = new System.Numerics.Vector3(a.X - centre.X, a.Y - centre.Y, a.Z - centre.Z);
            Assert.True(System.Numerics.Vector3.Dot(normal, toTriangle) > 0, "a triangle faces inwards");
        }

        Assert.Equal(surfaceArea, area, 0.01f);
    }

    [Fact]
    public void ABodysTrianglesAreItsShapesInWorldSpaceRelativeToTheOrigin()
    {
        var unit = new AjQuat { W = 1 };
        uint box = AddStatic(Box(1, 1, 1), new AjRVec3 { X = 10, Y = 2, Z = 5 }, unit);
        AjVec3 everything = V(-100, -100, -100);
        AjVec3 all = V(100, 100, 100);

        AjVec3[] triangles = TrianglesOf(box, default, everything, all);

        Assert.Equal(12 * 3, triangles.Length);
        (float[] min, float[] max) = Bounds(triangles);
        Assert.Equal([9f, 1f, 4f], min);
        Assert.Equal([11f, 3f, 6f], max);
        AssertClosedBox(triangles, V(10, 2, 5), 24);

        // Relative to another origin: the same shape moved the other way.
        AjVec3[] shifted = TrianglesOf(box, new AjRVec3 { X = 10, Y = 2, Z = 5 }, everything, all);
        (min, max) = Bounds(shifted);
        Assert.Equal([-1f, -1f, -1f], min);
        Assert.Equal([1f, 1f, 1f], max);

        // A box that misses the body gives nothing, and the capacity only limits what is written.
        Assert.Empty(TrianglesOf(box, default, V(20, 0, 0), V(21, 1, 1)));
        AjVec3* few = stackalloc AjVec3[3];
        Assert.Equal(12u, JoltApi.BodyGetTriangles(_world, box, default, everything, all, few, 1));
        Assert.Equal(0u, JoltApi.BodyGetTriangles(_world, unchecked((uint)JoltApi.InvalidBody), default, everything, all, few, 1));
    }

    [Fact]
    public void ARotatedScaledShapesTrianglesHaveTheRotationAndTheScaleApplied()
    {
        // A 1 x 1 x 1 half-extent box scaled to 2 x 1 x 3 half extents (4 x 2 x 6) and turned a quarter about Y: the long side lies along X.
        AjShape* scaled = Own(JoltApi.ShapeScaled(Box(1, 1, 1), V(2, 1, 3)));
        float half = MathF.Sqrt(0.5f);
        uint body = AddStatic(scaled, new AjRVec3 { X = 3, Y = 0, Z = -4 }, new AjQuat { Y = half, W = half });

        AjVec3[] triangles = TrianglesOf(body, default, V(-100, -100, -100), V(100, 100, 100));

        Assert.Equal(12 * 3, triangles.Length);
        (float[] min, float[] max) = Bounds(triangles);
        Assert.Equal(3 - 3f, min[0], 1e-4f);
        Assert.Equal(3 + 3f, max[0], 1e-4f);
        Assert.Equal(-1f, min[1], 1e-4f);
        Assert.Equal(1f, max[1], 1e-4f);
        Assert.Equal(-4 - 2f, min[2], 1e-4f);
        Assert.Equal(-4 + 2f, max[2], 1e-4f);
        AssertClosedBox(triangles, V(3, 0, -4), (2 * ((4 * 2) + (4 * 6) + (2 * 6))));
    }

    [Fact]
    public void ACompoundShapesTrianglesComeFromEveryChild()
    {
        AjShape* a = Box(1, 1, 1);
        AjShape* b = Box(1, 1, 1);
        AjShape*[] children = [a, b];
        AjVec3[] positions = [V(-5, 0, 0), V(5, 0, 0)];
        AjQuat[] rotations = [new AjQuat { W = 1 }, new AjQuat { W = 1 }];
        AjShape* compound;
        fixed (AjShape** c = children)
        fixed (AjVec3* p = positions)
        fixed (AjQuat* r = rotations)
        {
            compound = Own(JoltApi.ShapeStaticCompound(c, p, r, 2));
        }

        uint body = AddStatic(compound, new AjRVec3 { X = 100, Y = 0, Z = 0 }, new AjQuat { W = 1 });

        Assert.Equal(24 * 3, TrianglesOf(body, default, V(0, -10, -10), V(200, 10, 10)).Length);

        // Only the child at the far end touches this box.
        AjVec3[] one = TrianglesOf(body, default, V(104, -10, -10), V(110, 10, 10));
        Assert.Equal(12 * 3, one.Length);
        (float[] min, float[] max) = Bounds(one);
        Assert.Equal(104f, min[0]);
        Assert.Equal(106f, max[0]);
    }

    [Fact]
    public void AMeshShapeGivesOnlyTheTrianglesThatTouchTheBox()
    {
        // A strip of 40 separate triangles along X, a metre each.
        var vertices = new AjVec3[40 * 3];
        var indices = new uint[40 * 3];
        for (int i = 0; i < 40; i++)
        {
            vertices[i * 3] = V(i * 2, 0, 0);
            vertices[(i * 3) + 1] = V((i * 2) + 1, 0, 0);
            vertices[(i * 3) + 2] = V(i * 2, 0, 1);
            indices[i * 3] = (uint)(i * 3);
            indices[(i * 3) + 1] = (uint)((i * 3) + 1);
            indices[(i * 3) + 2] = (uint)((i * 3) + 2);
        }

        AjShape* mesh;
        fixed (AjVec3* v = vertices)
        fixed (uint* idx = indices)
        {
            mesh = Own(JoltApi.ShapeMesh(v, 120, idx, 40));
        }

        uint body = AddStatic(mesh, new AjRVec3 { X = 0, Y = 5, Z = 0 }, new AjQuat { W = 1 });

        Assert.Equal(40 * 3, TrianglesOf(body, default, V(-1, 0, -1), V(100, 10, 2)).Length);

        // x from 10.5 to 14.5: the triangles starting at 10 (to 11), 12 (to 13) and 14 (to 15) touch it, those at 8 and 16 do not.
        AjVec3[] clipped = TrianglesOf(body, default, V(10.5f, 0, -1), V(14.5f, 10, 2));
        Assert.Equal(3 * 3, clipped.Length);
        (float[] min, float[] max) = Bounds(clipped);
        Assert.Equal(10f, min[0], 1e-3f); // a mesh shape's vertices are compressed to a fine grid
        Assert.Equal(15f, max[0], 1e-3f);
        Assert.Equal(5f, min[1], 1e-3f);
    }

    [Fact]
    public void ATriangleFarFromTheOriginKeepsItsPrecisionRelativeToAnOriginThere()
    {
        // 3 million metres out a float is 0.25 m coarse; relative to an origin next to the body the corners are exact.
        const double Far = 3_000_001.5;
        uint box = AddStatic(Box(0.5f, 0.5f, 0.5f), new AjRVec3 { X = Far, Y = 0.5, Z = -Far }, new AjQuat { W = 1 });

        AjVec3[] triangles = TrianglesOf(box, new AjRVec3 { X = 3_000_000, Y = 0, Z = -3_000_000 }, V(-10, -10, -10), V(10, 10, 10));

        Assert.Equal(12 * 3, triangles.Length);
        (float[] min, float[] max) = Bounds(triangles);
        Assert.Equal([1f, 0f, -2f], min);
        Assert.Equal([2f, 1f, -1f], max);
    }

    private const ulong ExpectedHash = 4701856666363133479UL; // recorded on Linux (GCC) with SSE 4.2 and unchanged by the move from JoltC to our own C API; the same on AVX2 and with 1, 2 or 7 threads

    private const ulong ExpectedVehicleHash = 16700784683781290413UL; // recorded on Linux (GCC); clang gives the same, and another one when it may fuse
}
