using System;
using Weft.Native.Jolt;
using Xunit;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Native.Tests;

/// <summary>The constraints of our C API (<c>aj_constraint_*</c>): each kind holds what it says, limits and motors work, the state reads back, and a body that goes takes its constraints off.</summary>
public unsafe partial class JoltSmokeTests
{
    private const float Pi = MathF.PI;

    private static uint NoBody => unchecked((uint)JoltApi.InvalidBody);

    private static AjConstraintLimits Free(AjConstraintKind kind)
    {
        var limits = new AjConstraintLimits { Min = -Pi, Max = Pi, SwingNormal = Pi, SwingPlane = Pi };
        if (kind == AjConstraintKind.Slider)
        {
            limits.Min = -1e30f;
            limits.Max = 1e30f;
        }
        else if (kind == AjConstraintKind.Distance)
        {
            limits.Min = -1;
            limits.Max = -1;
        }

        return limits;
    }

    // A constraint between `a` (or the world) and `b`, with both frames at `anchor` and the axis along X (Y up) unless told otherwise.
    private AjConstraint* Constrain(AjConstraintKind kind, uint a, uint b, AjRVec3 anchor, AjConstraintLimits? limits = null, AjConstraintMotor motor = default, AjVec3? axis = null, AjVec3? normal = null, AjRVec3? anchorB = null)
    {
        AjVec3 x = axis ?? new AjVec3 { X = 1 };
        AjVec3 y = normal ?? new AjVec3 { Y = 1 };
        var desc = new AjConstraintDesc
        {
            Kind = (int)kind,
            BodyA = a,
            BodyB = b,
            PositionA = anchor,
            AxisXA = x,
            AxisYA = y,
            PositionB = anchorB ?? anchor,
            AxisXB = x,
            AxisYB = y,
            Limits = limits ?? Free(kind),
            Motor = motor,
        };
        AjConstraint* constraint = JoltApi.ConstraintCreate(_world, &desc);
        Assert.True(constraint != null);
        return constraint;
    }

    private static AjRVec3 At(double x, double y, double z) => new() { X = x, Y = y, Z = z };

    private uint FloatingBox(double x, double y, double z, float gravityFactor = 0, float mass = 10, AjMotionType motion = AjMotionType.Dynamic)
    {
        var desc = new AjBodyDesc
        {
            Shape = Box(0.25f, 0.25f, 0.25f),
            Position = At(x, y, z),
            Rotation = new AjQuat { W = 1 },
            Motion = motion,
            Layers = 1,
            Mask = (uint)JoltApi.LayerBits,
            Friction = 0.2f,
            GravityFactor = gravityFactor,
            Mass = mass,
            AllowSleeping = false,
        };
        uint id = JoltApi.BodyCreate(_world, &desc);
        Assert.NotEqual(NoBody, id);
        return id;
    }

    private static AjConstraintState StateOf(AjConstraint* constraint)
    {
        AjConstraintState state;
        Assert.True(JoltApi.ConstraintGetState(constraint, &state));
        return state;
    }

    private static double Distance(AjRVec3 a, AjRVec3 b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)) + ((a.Z - b.Z) * (a.Z - b.Z)));

    [Fact]
    public void ABodyOnAPointConstraintToTheWorldSwingsAndKeepsItsDistanceToTheAnchor()
    {
        uint ball = FloatingBox(2, 0, 0, gravityFactor: 1);
        _ = Constrain(AjConstraintKind.Point, NoBody, ball, At(0, 0, 0));

        double lowest = 0;
        for (int i = 0; i < 240; i++)
        {
            Simulate(1);
            AjRVec3 position = PositionOf(ball);
            Assert.InRange(Distance(position, At(0, 0, 0)), 1.97, 2.03);
            lowest = Math.Min(lowest, position.Y);
        }

        Assert.True(lowest < -1.9, $"the body swung down to {lowest}");
    }

    [Fact]
    public void AHingeKeepsABodyInThePlaneOfItsAxisAndReadsItsAngle()
    {
        uint door = FloatingBox(2, 0, 0, gravityFactor: 1);
        AjConstraint* hinge = Constrain(AjConstraintKind.Hinge, NoBody, door, At(0, 0, 0), axis: new AjVec3 { Z = 1 }, normal: new AjVec3 { X = 1 });
        JoltApi.BodySetAngularVelocity(_world, door, new AjVec3 { Y = 3 }); // a spin the hinge does not allow
        JoltApi.BodySetLinearVelocity(_world, door, new AjVec3 { Z = 2 });

        float lowest = 0;
        for (int i = 0; i < 120; i++)
        {
            Simulate(1);
            lowest = Math.Min(lowest, StateOf(hinge).Value);
            Assert.InRange(PositionOf(door).Z, i < 40 ? -0.12 : -0.03, i < 40 ? 0.12 : 0.03); // the push along the axis is taken out within a few steps
        }

        Assert.True(lowest < -1.2f, $"it swung to {lowest} rad"); // counter-clockwise about +Z is up: a body at +X falls to negative angles
    }

    [Fact]
    public void AHingeLimitHoldsAndItsStateReadsAngleAndVelocity()
    {
        uint door = FloatingBox(2, 0, 0, gravityFactor: 1);
        AjConstraintLimits limits = Free(AjConstraintKind.Hinge);
        limits.Min = -0.5f;
        limits.Max = 0;
        AjConstraint* hinge = Constrain(AjConstraintKind.Hinge, NoBody, door, At(0, 0, 0), limits, axis: new AjVec3 { Z = 1 }, normal: new AjVec3 { X = 1 });

        float lowest = 0;
        for (int i = 0; i < 180; i++)
        {
            Simulate(1);
            lowest = Math.Min(lowest, StateOf(hinge).Value);
            Assert.InRange(StateOf(hinge).Value, -0.55f, 0.05f);
        }

        Assert.InRange(lowest, -0.55f, -0.45f); // it reached the limit and rests on it
        Assert.InRange(Math.Abs(StateOf(hinge).Velocity), 0, 0.1f);

        // The limit moves without remaking the constraint.
        limits.Min = -1.0f;
        JoltApi.ConstraintSetLimits(hinge, &limits);
        Simulate(180);
        Assert.InRange(StateOf(hinge).Value, -1.05f, -0.9f);
    }

    [Fact]
    public void ASliderMovesAlongItsAxisOnlyAndStopsAtItsLimits()
    {
        uint drawer = FloatingBox(0, 0, 0, gravityFactor: 1);
        AjConstraintLimits limits = Free(AjConstraintKind.Slider);
        limits.Min = -1;
        limits.Max = 2;
        AjConstraint* slider = Constrain(AjConstraintKind.Slider, NoBody, drawer, At(0, 0, 0), limits);
        JoltApi.BodyAddImpulse(_world, drawer, new AjVec3 { X = 400, Y = 100, Z = 100 });

        Simulate(120);

        AjRVec3 position = PositionOf(drawer);
        Assert.InRange(position.Y, -0.03, 0.03);
        Assert.InRange(position.Z, -0.03, 0.03);
        Assert.InRange(position.X, 1.9, 2.05); // pushed to the upper limit
        Assert.InRange(StateOf(slider).Value, 1.9f, 2.05f);

        JoltApi.BodyAddImpulse(_world, drawer, new AjVec3 { X = -2000 });
        Simulate(180);
        Assert.InRange(PositionOf(drawer).X, -1.05, -0.9);
    }

    [Fact]
    public void AVelocityMotorReachesItsSpeedAndAPositionMotorItsAngle()
    {
        uint wheel = FloatingBox(1, 0, 0);
        AjConstraint* hinge = Constrain(AjConstraintKind.Hinge, NoBody, wheel, At(0, 0, 0), axis: new AjVec3 { Z = 1 }, normal: new AjVec3 { X = 1 }, motor: new AjConstraintMotor { Mode = (int)AjMotorMode.Velocity, Target = 1.5f });

        Simulate(90);

        Assert.Equal(1.5f, StateOf(hinge).Velocity, 0.05f);

        // Position mode, swapped in place: to a quarter turn and stays.
        var toAngle = new AjConstraintMotor { Mode = (int)AjMotorMode.Position, Target = Pi / 4, SpringFrequency = 4, SpringDamping = 1 };
        JoltApi.ConstraintSetMotor(hinge, &toAngle);
        Simulate(240);
        Assert.Equal(Pi / 4, StateOf(hinge).Value, 0.02f);
        Assert.InRange(Math.Abs(StateOf(hinge).Velocity), 0, 0.05f);
    }

    [Fact]
    public void ASliderMotorDrivesToAPosition()
    {
        uint piston = FloatingBox(0, 0, 0);
        AjConstraintLimits limits = Free(AjConstraintKind.Slider);
        limits.Min = 0;
        limits.Max = 3;
        AjConstraint* slider = Constrain(AjConstraintKind.Slider, NoBody, piston, At(0, 0, 0), limits, motor: new AjConstraintMotor { Mode = (int)AjMotorMode.Position, Target = 1.5f, SpringFrequency = 3, SpringDamping = 1 });

        Simulate(240);

        Assert.Equal(1.5f, StateOf(slider).Value, 0.03f);
    }

    [Fact]
    public void AFixedConstraintHoldsTwoBodiesTogetherAsTheyFall()
    {
        AddGround();
        uint a = FloatingBox(0, 4, 0, gravityFactor: 1);
        uint b = FloatingBox(1, 4, 0, gravityFactor: 1);
        _ = Constrain(AjConstraintKind.Fixed, a, b, At(0.5, 4, 0));
        JoltApi.BodySetAngularVelocity(_world, a, new AjVec3 { X = 2, Y = 1, Z = 3 });

        for (int i = 0; i < 180; i++)
        {
            Simulate(1);
            Assert.InRange(Distance(PositionOf(a), PositionOf(b)), 0.97, 1.03);
        }

        Assert.True(PositionOf(a).Y < 2, "they fell");
    }

    [Fact]
    public void AFixedConstraintToTheWorldHoldsABodyWhereItIs()
    {
        uint body = FloatingBox(3, 5, 1, gravityFactor: 1);
        _ = Constrain(AjConstraintKind.Fixed, NoBody, body, At(3, 5, 1));

        Simulate(120);

        Assert.InRange(Distance(PositionOf(body), At(3, 5, 1)), 0, 0.02);
    }

    [Fact]
    public void ADistanceConstraintIsARopeThatLetsGoSlackAndThenHolds()
    {
        uint weight = FloatingBox(1, 0, 0, gravityFactor: 1);
        AjConstraintLimits limits = Free(AjConstraintKind.Distance);
        limits.Min = 0;
        limits.Max = 2.5f;
        AjConstraint* rope = Constrain(AjConstraintKind.Distance, NoBody, weight, At(0, 0, 0), limits, anchorB: At(1, 0, 0)); // from the world's point to the weight's center

        double longest = 0;
        for (int i = 0; i < 300; i++)
        {
            Simulate(1);
            longest = Math.Max(longest, Distance(PositionOf(weight), At(0, 0, 0)));
        }

        Assert.InRange(longest, 2.3, 2.6); // it fell until the rope was taut (it gives a little when it catches the fall)
        Assert.InRange(PositionOf(weight).Y, -2.6, -1.5);
        Assert.InRange(StateOf(rope).Value, 2.3f, 2.52f);
    }

    [Fact]
    public void ADistanceConstraintWithoutLimitsKeepsTheDistanceItWasMadeAt()
    {
        uint weight = FloatingBox(0, 3, 0, gravityFactor: 1);
        AjConstraintLimits limits = Free(AjConstraintKind.Distance);
        limits.Min = -1;
        limits.Max = -1;
        _ = Constrain(AjConstraintKind.Distance, NoBody, weight, At(0, 0, 0), limits, anchorB: At(0, 3, 0));

        Simulate(120);

        Assert.InRange(Distance(PositionOf(weight), At(0, 0, 0)), 2.97, 3.03);
    }

    [Fact]
    public void AConeKeepsTheAxesWithinItsHalfAngle()
    {
        uint arm = FloatingBox(1, 0, 0, gravityFactor: 1);
        AjConstraintLimits limits = Free(AjConstraintKind.Cone);
        limits.SwingNormal = Pi / 6;
        AjConstraint* cone = Constrain(AjConstraintKind.Cone, NoBody, arm, At(0, 0, 0), limits);

        float widest = 0;
        for (int i = 0; i < 240; i++)
        {
            Simulate(1);
            widest = Math.Max(widest, StateOf(cone).Value);
        }

        Assert.InRange(widest, Pi / 6 - 0.05f, Pi / 6 + 0.06f);
    }

    [Fact]
    public void ASwingTwistLimitsTheTwistAndTheSwing()
    {
        uint limb = FloatingBox(0.5, 0, 0);
        AjConstraintLimits limits = Free(AjConstraintKind.SwingTwist);
        limits.Min = -0.4f;
        limits.Max = 0.6f;
        limits.SwingNormal = 0.3f;
        limits.SwingPlane = 0.3f;
        AjConstraint* joint = Constrain(AjConstraintKind.SwingTwist, NoBody, limb, At(0, 0, 0), limits);
        JoltApi.BodySetAngularVelocity(_world, limb, new AjVec3 { X = 4 });

        Simulate(90);

        Assert.InRange(StateOf(joint).Value, 0.5f, 0.65f); // the twist stopped at its upper limit

        JoltApi.BodySetAngularVelocity(_world, limb, new AjVec3 { Z = 5 });
        Simulate(60);
        Assert.InRange(PositionOf(limb).Y, -0.2, 0.2); // swung no more than a cone of 0.3 rad would take half a metre
    }

    [Fact]
    public void ASixDofConstraintFreesLimitsAndFixesEachAxis()
    {
        uint body = FloatingBox(0, 0, 0, gravityFactor: 1);
        var limits = new AjConstraintLimits();
        limits.AxisMode[0] = (byte)AjAxisMode.Free; // along X
        limits.AxisMode[1] = (byte)AjAxisMode.Limited; // along Y, down to -0.5
        limits.AxisMin[1] = -0.5f;
        limits.AxisMax[1] = 0.25f;
        limits.AxisMode[2] = (byte)AjAxisMode.Fixed;
        limits.AxisMode[3] = (byte)AjAxisMode.Fixed;
        limits.AxisMode[4] = (byte)AjAxisMode.Fixed;
        limits.AxisMode[5] = (byte)AjAxisMode.Fixed;
        _ = Constrain(AjConstraintKind.SixDof, NoBody, body, At(0, 0, 0), limits);
        JoltApi.BodyAddImpulse(_world, body, new AjVec3 { X = 100, Z = 100 });
        JoltApi.BodySetAngularVelocity(_world, body, new AjVec3 { X = 3, Y = 3 });

        Simulate(120);

        AjRVec3 position = PositionOf(body);
        Assert.InRange(position.Y, -0.53, -0.45); // fell to its lower limit
        Assert.InRange(position.Z, -0.03, 0.03);
        Assert.True(position.X > 5, $"slid along X to {position.X}");
        AjQuat rotation;
        AjRVec3 ignored;
        JoltApi.BodyGetPose(_world, body, &ignored, &rotation);
        Assert.InRange(Math.Abs(rotation.W), 0.99, 1.001); // it did not turn
    }

    [Fact]
    public void TheImpulseOfAConstraintHoldingAWeightIsTheWeightTimesTheStep()
    {
        uint weight = FloatingBox(0, -1, 0, gravityFactor: 1, mass: 10);
        AjConstraint* point = Constrain(AjConstraintKind.Point, NoBody, weight, At(0, 0, 0));

        Simulate(120);

        AjConstraintState state = StateOf(point);
        float force = state.PositionImpulse / Step;
        Assert.InRange(force, 10 * 9.81f * 0.9f, 10 * 9.81f * 1.1f);
        Assert.Equal(0f, state.RotationImpulse, 0.1f);
    }

    [Fact]
    public void ADisabledConstraintHoldsNothingAndEnablingItHoldsAgain()
    {
        uint weight = FloatingBox(0, -2, 0, gravityFactor: 1);
        AjConstraint* rope = Constrain(AjConstraintKind.Point, NoBody, weight, At(0, 0, 0));
        Assert.True(JoltApi.ConstraintGetEnabled(rope));
        JoltApi.ConstraintSetEnabled(rope, false);

        Simulate(30);

        Assert.False(JoltApi.ConstraintGetEnabled(rope));
        double fallen = PositionOf(weight).Y;
        Assert.True(fallen < -3, $"it fell to {fallen}");

        JoltApi.ConstraintSetEnabled(rope, true);
        JoltApi.BodySetLinearVelocity(_world, weight, default);
        Simulate(120);
        Assert.InRange(Distance(PositionOf(weight), At(0, 0, 0)), 0, Distance(At(0, fallen, 0), At(0, 0, 0)) + 0.05);
    }

    [Fact]
    public void ABodyThatGoesTakesItsConstraintsOffAndTheHandleLivesOn()
    {
        uint before = JoltApi.WorldGetConstraintCount(_world);
        uint a = FloatingBox(0, 0, 0);
        uint b = FloatingBox(1, 0, 0);
        AjConstraint* joint = Constrain(AjConstraintKind.Point, a, b, At(0.5, 0, 0));
        AjConstraint* second = Constrain(AjConstraintKind.Fixed, NoBody, b, At(1, 0, 0));
        Assert.Equal(before + 2, JoltApi.WorldGetConstraintCount(_world));
        Assert.True(JoltApi.ConstraintIsAlive(joint));

        JoltApi.BodyDestroy(_world, a);

        Assert.Equal(before + 1, JoltApi.WorldGetConstraintCount(_world));
        Assert.False(JoltApi.ConstraintIsAlive(joint));
        AjConstraintState state;
        Assert.False(JoltApi.ConstraintGetState(joint, &state));
        JoltApi.ConstraintSetEnabled(joint, true); // harmless
        Simulate(5);

        JoltApi.ConstraintDestroy(joint);
        JoltApi.ConstraintDestroy(second);
        Assert.Equal(before, JoltApi.WorldGetConstraintCount(_world));
        JoltApi.BodyDestroy(_world, b);
    }

    [Fact]
    public void AConstraintOfNothingToHoldIsRefused()
    {
        uint body = FloatingBox(0, 0, 0);
        var both = new AjConstraintDesc { Kind = (int)AjConstraintKind.Point, BodyA = NoBody, BodyB = NoBody, Limits = Free(AjConstraintKind.Point) };
        Assert.True(JoltApi.ConstraintCreate(_world, &both) == null);

        var unknown = new AjConstraintDesc { Kind = 99, BodyA = NoBody, BodyB = body, Limits = Free(AjConstraintKind.Point) };
        Assert.True(JoltApi.ConstraintCreate(_world, &unknown) == null);

        var gone = new AjConstraintDesc { Kind = (int)AjConstraintKind.Point, BodyA = NoBody, BodyB = body + 12345, Limits = Free(AjConstraintKind.Point) };
        Assert.True(JoltApi.ConstraintCreate(_world, &gone) == null);
    }

    [Fact]
    public void IgnoringAPairIsCountedSoTwoCallersCanShareIt()
    {
        AddGround();
        uint a = AddBody(Sphere(0.5f), 0, 1, 0);
        uint b = AddBody(Sphere(0.5f), 0.3, 1, 0);
        JoltApi.IgnorePair(_world, a, b);
        JoltApi.IgnorePair(_world, b, a);
        JoltApi.AllowPair(_world, a, b);
        Simulate(30);
        Assert.InRange(Distance(PositionOf(a), PositionOf(b)), 0.29, 0.31); // still passing through each other (not pushed apart)

        JoltApi.AllowPair(_world, a, b);
    }
}
