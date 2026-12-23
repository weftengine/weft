using System.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>What a <see cref="Joint"/> allows the two bodies to do. Fixed is 0 so that a component a scene file leaves the field out of holds the bodies rigidly.</summary>
public enum JointKind : byte
{
    /// <summary>No movement and no turning: the two bodies are one (a plank nailed to a wall).</summary>
    Fixed = 0,

    /// <summary>The anchors are one point and the bodies turn freely about it (a ball joint, a link of a chain).</summary>
    Point = 1,

    /// <summary>Turns about <see cref="Joint.Axis"/> only (a door, a wheel). Limits, a motor and a spring on the limits.</summary>
    Hinge = 2,

    /// <summary>Moves along <see cref="Joint.Axis"/> only (a drawer, a piston). Limits, a motor and a spring on the limits.</summary>
    Slider = 3,

    /// <summary>Keeps the anchors between a shortest and a longest distance (a rope; with a spring on the limits, a spring). The bodies turn freely.</summary>
    Distance = 4,

    /// <summary>The joint's axis on one body stays within <see cref="Joint.SwingLimit"/> degrees of the same axis on the other (a shoulder without a twist limit); the bodies turn freely about it.</summary>
    Cone = 5,

    /// <summary>A limb joint: the axis is the twist axis; the swing is limited to a cone (<see cref="Joint.SwingLimit"/> about the frame's Y axis and <see cref="Joint.SwingLimit2"/> about its Z) and the twist to <see cref="Joint.LowerLimit"/> to <see cref="Joint.UpperLimit"/>.</summary>
    SwingTwist = 6,

    /// <summary>Each of the three movements and three turnings is fixed, free or limited (<see cref="Joint.MoveX"/> to <see cref="Joint.TurnZ"/>).</summary>
    SixDof = 7,
}

/// <summary>What a <see cref="Joint"/>'s motor drives to.</summary>
public enum JointMotorMode : byte
{
    /// <summary>No motor.</summary>
    Off = 0,

    /// <summary>To a speed (<see cref="Joint.MotorTarget"/>: degrees per second for a hinge and a swing-twist's twist, metres per second for a slider).</summary>
    Velocity = 1,

    /// <summary>To an angle (degrees) or position (metres), held by a spring (<see cref="Joint.MotorFrequency"/>, <see cref="Joint.MotorDamping"/>).</summary>
    Position = 2,
}

/// <summary>How one axis of a six-degrees-of-freedom <see cref="Joint"/> moves.</summary>
public enum JointAxisMode : byte
{
    /// <summary>It does not move.</summary>
    Fixed = 0,

    /// <summary>It moves freely.</summary>
    Free = 1,

    /// <summary>It moves within a range (<see cref="Joint.LinearLower"/>, <see cref="Joint.AngularLower"/> and their upper limits).</summary>
    Limited = 2,
}

/// <summary>
/// Holds two bodies to each other, or one body to the world: a hinge, a slider, a rope, a ball joint, a limb joint (Jolt's constraints). The component is on the entity that is the joint's frame: an entity of
/// the first body, or a child of it (a body can have as many joints as it has entities, each a child with a <see cref="Joint"/>; a component is one per entity). Its <see cref="Anchor"/> and
/// <see cref="Axis"/> are in that entity's own space, and the body it moves with is the entity itself or the nearest entity above it that has one. <see cref="Connected"/> is the other body (any entity of it), or none
/// for the world. See <c>Docs/manual/physics/joints.md</c>.
/// </summary>
/// <remarks>
/// The joint is made when both bodies exist, and again when a structural field changes (<see cref="Kind"/>, <see cref="Connected"/>, <see cref="Anchor"/>, <see cref="Axis"/>, the connected anchor) or a body is made again; it
/// is removed with either body or with the component. <see cref="LowerLimit"/> and the other limits, the motor, <see cref="Disabled"/> and <see cref="Broken"/> change in place. The pose the bodies are in
/// when the joint is made is its rest: a hinge angle of 0, a slider position of 0. Units: degrees for angles, metres, hertz, newtons and newton metres. Every field is made so that 0 is the usual value.
/// </remarks>
[Component(Local = true)]
public struct Joint
{
    /// <summary>What the joint allows: fixed (0), point, hinge, slider, distance, cone, swing-twist or six-DOF.</summary>
    [Property(Category = "Joint")]
    public JointKind Kind;

    /// <summary>The other body, as any entity of it (its <c>Rigidbody</c> entity, or a collider below it). None holds the body to the world, which never moves. A kinematic or static body can be the other side.</summary>
    [Property(Category = "Joint")]
    public Entity Connected;

    /// <summary>The joint's point on this body, in the space of the entity the component is on.</summary>
    [Property(Step = 0.05, Category = "Anchor")]
    public Vector3 Anchor;

    /// <summary>
    /// The joint's axis in the entity's own space (the hinge's, the slider's, a cone's or a limb's twist axis). 0 is +X. The frame the swing and six-DOF limits are measured in has this as its X axis, and the
    /// entity's own Y (Z if the axis is along Y) as the nearest to its Y.
    /// </summary>
    [Property(Step = 0.05, Category = "Anchor")]
    public Vector3 Axis;

    /// <summary>The point on the connected body is the one in <see cref="ConnectedAnchor"/> and not the one that meets <see cref="Anchor"/> in the pose the bodies are in when the joint is made. The joint then pulls the bodies together.</summary>
    [Property(Category = "Anchor")]
    public bool ManualConnectedAnchor;

    /// <summary>With <see cref="ManualConnectedAnchor"/>: the joint's point on the connected body, in the space of the connected entity (in the world for none).</summary>
    [Property(Step = 0.05, Category = "Anchor")]
    public Vector3 ConnectedAnchor;

    /// <summary>
    /// Hinge: the lowest angle in degrees (at most 0: the pose the joint was made in is 0). Slider: the lowest position in metres (at most 0). Distance: the shortest distance in metres. Swing-twist: the lowest twist in
    /// degrees. For a hinge, slider and swing-twist, lower and upper both 0 means no limit; for a distance both 0 is a rope: no shorter than 0, no longer than the distance when the joint was made.
    /// </summary>
    [Property(Step = 1, Category = "Limits")]
    public float LowerLimit;

    /// <summary>Hinge: the highest angle in degrees (at least 0). Slider: the highest position in metres (at least 0). Distance: the longest distance in metres (the same as the lower for a rod). Swing-twist: the highest twist in degrees. See <see cref="LowerLimit"/>.</summary>
    [Property(Step = 1, Category = "Limits")]
    public float UpperLimit;

    /// <summary>Cone: the half angle of the cone in degrees (0 to 180). Swing-twist: the half angle of the swing about the frame's Y axis.</summary>
    [Property(Min = 0, Max = 180, Step = 1, Category = "Limits")]
    public float SwingLimit;

    /// <summary>Swing-twist: the half angle of the swing about the frame's Z axis, in degrees.</summary>
    [Property(Min = 0, Max = 180, Step = 1, Category = "Limits")]
    public float SwingLimit2;

    /// <summary>The frequency in hertz of a spring that makes the limits (hinge, slider, distance, six-DOF movement) soft: they give a little and push back, as a spring does. 0 is a hard limit. For a distance with the same lower and upper, this is a spring of that length.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Limits")]
    public float LimitSpring;

    /// <summary>The damping ratio of the limit spring: 0 swings on, 1 settles without overshoot.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Limits")]
    public float LimitDamping;

    /// <summary>Six-DOF: how the joint's frame moves along its X axis.</summary>
    [Property(Category = "Axes")]
    public JointAxisMode MoveX;

    /// <summary>Six-DOF: along Y.</summary>
    [Property(Category = "Axes")]
    public JointAxisMode MoveY;

    /// <summary>Six-DOF: along Z.</summary>
    [Property(Category = "Axes")]
    public JointAxisMode MoveZ;

    /// <summary>Six-DOF: how it turns about the frame's X axis (the twist).</summary>
    [Property(Category = "Axes")]
    public JointAxisMode TurnX;

    /// <summary>Six-DOF: about Y.</summary>
    [Property(Category = "Axes")]
    public JointAxisMode TurnY;

    /// <summary>Six-DOF: about Z.</summary>
    [Property(Category = "Axes")]
    public JointAxisMode TurnZ;

    /// <summary>Six-DOF: the lowest position along X, Y and Z, in metres, of the axes that are limited.</summary>
    [Property(Step = 0.05, Category = "Axes")]
    public Vector3 LinearLower;

    /// <summary>Six-DOF: the highest position along X, Y and Z, in metres.</summary>
    [Property(Step = 0.05, Category = "Axes")]
    public Vector3 LinearUpper;

    /// <summary>Six-DOF: the lowest angle about X, Y and Z, in degrees, of the axes that are limited (-180 to 180; the swing about Y and Z is as wide either way: the upper counts).</summary>
    [Property(Step = 1, Category = "Axes")]
    public Vector3 AngularLower;

    /// <summary>Six-DOF: the highest angle about X, Y and Z, in degrees.</summary>
    [Property(Step = 1, Category = "Axes")]
    public Vector3 AngularUpper;

    /// <summary>A hinge, slider and the twist of a swing-twist can have a motor: off (0), to a speed, or to a position.</summary>
    [Property(Category = "Motor")]
    public JointMotorMode MotorMode;

    /// <summary>The speed (degrees per second for a hinge and a twist, metres per second for a slider) or the position (degrees, metres) the motor drives to.</summary>
    [Property(Step = 1, Category = "Motor")]
    public float MotorTarget;

    /// <summary>The most force (slider, newtons) or torque (hinge and twist, newton metres) the motor uses; 0 is no limit.</summary>
    [Property(Min = 0, Step = 1, Category = "Motor")]
    public float MotorMaxForce;

    /// <summary>A position motor: the frequency in hertz of the spring that pulls to the target. 0 is 4 Hz.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Motor")]
    public float MotorFrequency;

    /// <summary>A position motor: the damping ratio of that spring. 0 is 1 (no overshoot) unless the frequency is set too.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Motor")]
    public float MotorDamping;

    /// <summary>The force in newtons the joint can hold; over it the joint breaks (<see cref="Broken"/>, and <c>physics.joint_broken</c>). 0 never breaks by force.</summary>
    [Property(Min = 0, Step = 10, Category = "Breaking")]
    public float BreakForce;

    /// <summary>The torque in newton metres the joint can hold; over it the joint breaks. 0 never breaks by torque.</summary>
    [Property(Min = 0, Step = 10, Category = "Breaking")]
    public float BreakTorque;

    /// <summary>The two bodies still collide with each other. Off (0) is the usual: a door does not collide with its frame.</summary>
    [Property(Category = "Joint")]
    public bool CollideConnected;

    /// <summary>The joint holds nothing while this is set.</summary>
    [Property(Category = "Joint")]
    public bool Disabled;

    /// <summary>Set by the physics when the joint broke; it is saved, and scripts read it. Setting it to false again re-joins the bodies, where they are.</summary>
    [Property(Category = "Breaking")]
    public bool Broken;

    /// <summary>What a joint starts as when an editor adds it: a hinge about the entity's Y axis (a door).</summary>
    public static Joint Default => new() { Kind = JointKind.Hinge, Axis = Vector3.UnitY };

    /// <summary>
    /// Whether <paramref name="other"/> needs the constraint to be made again: what is not changed in place (the kind, the other body, the anchors and the axis). The limits, the motor, the breaking
    /// thresholds, <see cref="CollideConnected"/>, <see cref="Disabled"/> and <see cref="Broken"/> are.
    /// </summary>
    internal readonly bool SameStructure(in Joint other) =>
        Kind == other.Kind && Connected == other.Connected && Anchor == other.Anchor && Axis == other.Axis && ManualConnectedAnchor == other.ManualConnectedAnchor && (!ManualConnectedAnchor || ConnectedAnchor == other.ConnectedAnchor);

    /// <summary>Whether the limits (and their spring) of <paramref name="other"/> are these.</summary>
    internal readonly bool SameLimits(in Joint other) =>
        LowerLimit == other.LowerLimit && UpperLimit == other.UpperLimit && SwingLimit == other.SwingLimit && SwingLimit2 == other.SwingLimit2 && LimitSpring == other.LimitSpring
        && LimitDamping == other.LimitDamping && MoveX == other.MoveX && MoveY == other.MoveY && MoveZ == other.MoveZ && TurnX == other.TurnX && TurnY == other.TurnY && TurnZ == other.TurnZ
        && LinearLower == other.LinearLower && LinearUpper == other.LinearUpper && AngularLower == other.AngularLower && AngularUpper == other.AngularUpper;

    /// <summary>Whether the motor of <paramref name="other"/> is this one.</summary>
    internal readonly bool SameMotor(in Joint other) =>
        MotorMode == other.MotorMode && MotorTarget == other.MotorTarget && MotorMaxForce == other.MotorMaxForce && MotorFrequency == other.MotorFrequency && MotorDamping == other.MotorDamping;
}

/// <summary>What a joint is doing now (<see cref="PhysicsWorld.TryGetJointState"/>).</summary>
/// <param name="Kind">The kind of the joint.</param>
/// <param name="Value">A hinge's, a cone's and a swing-twist's angle in degrees (a hinge: of the entity's body relative to the connected one, about the axis, 0 in the pose the joint was made in); a slider's position or a distance's length in metres; else 0.</param>
/// <param name="Velocity">How fast <paramref name="Value"/> changes, in degrees per second or metres per second.</param>
/// <param name="Force">The force in newtons that held the anchors together during the last step.</param>
/// <param name="Torque">The torque in newton metres that held the turning during the last step.</param>
/// <param name="Broken">The joint broke (<see cref="Joint.Broken"/>).</param>
public readonly record struct JointState(JointKind Kind, float Value, float Velocity, float Force, float Torque, bool Broken);

#pragma warning restore CA1051
