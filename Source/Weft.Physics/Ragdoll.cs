using System.Collections.Generic;
using System.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>What a <see cref="Ragdoll"/> does with the character's body.</summary>
public enum RagdollMode : byte
{
    /// <summary>The animation moves the skin and the body is not simulated. With <see cref="Ragdoll.Hitboxes"/> the parts are kinematic bodies that follow the animation (shots and overlaps hit them); without it there are no bodies.</summary>
    Off = 0,

    /// <summary>Limp: the parts are dynamic bodies that fall, collide and are pushed, starting from the pose and the speeds the animation had.</summary>
    Simulated = 1,

    /// <summary>The parts are dynamic bodies whose joints are driven towards the animation (<see cref="Ragdoll.Strength"/>): a character that is hit and staggers, and holds its pose otherwise.</summary>
    Powered = 2,
}

/// <summary>
/// The skeleton of a skinned model as a ragdoll: on the entity that draws the model, it makes the model's ragdoll (<c>&lt;Ragdoll/&gt;</c> in its import settings) into physics bodies. <see cref="Mode"/> is what it does:
/// off, limp (<see cref="RagdollMode.Simulated"/>) or driven towards the animation (<see cref="RagdollMode.Powered"/>). The skin blends between the animation and the bodies over <see cref="BlendTime"/> as the mode
/// changes, and the entity follows the pelvis while the bodies are simulated. A part's body reports the entity: queries and collision events of a part have the ragdoll's entity (and the joint's name in <see cref="PhysicsHit.Part"/>).
/// See <c>Docs/manual/physics/ragdolls.md</c>. Every field is made so that 0 is the usual value.
/// </summary>
[Component(Local = true)]
public struct Ragdoll
{
    /// <summary>Off (the animation), simulated (limp) or powered (driven towards the animation).</summary>
    [Property(Category = "Ragdoll")]
    public RagdollMode Mode;

    /// <summary>With <see cref="Mode"/> off: the parts are kinematic bodies that follow the animation, so that a ray or an overlap finds the character's limbs. Without it an animated character has no bodies.</summary>
    [Property(Category = "Ragdoll")]
    public bool Hitboxes;

    /// <summary>How hard a powered ragdoll holds its pose: 0 to 1 and over (the motors' stiffness and torque limit scale with it). 0 is 0.5.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Ragdoll")]
    public float Strength;

    /// <summary>The seconds the skin takes to go from the animation to the bodies and back when <see cref="Mode"/> changes. 0 is 0.2.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Ragdoll")]
    public float BlendTime;

    /// <summary>The layer the parts are in, 0 to 13 (<see cref="PhysicsLayers"/>); they collide with every layer. 0 is the default layer.</summary>
    [Property(Min = 0, Max = PhysicsLayers.Count - 1, Category = "Collision")]
    public byte Layer;

    /// <summary>A ragdoll that is off, with no hitboxes: what a component made in a script starts as.</summary>
    public static Ragdoll Default => default;
}

#pragma warning restore CA1051

/// <summary>What a part of a model's ragdoll is shaped like.</summary>
public enum RagdollPartShape : byte
{
    /// <summary>A capsule along the part's Y axis, <see cref="RagdollPartTemplate.Length"/> from tip to tip.</summary>
    Capsule = 0,

    /// <summary>A box of <see cref="RagdollPartTemplate.Length"/> along Y and twice <see cref="RagdollPartTemplate.Radius"/> across.</summary>
    Box = 1,

    /// <summary>A sphere of <see cref="RagdollPartTemplate.Radius"/>.</summary>
    Sphere = 2,
}

/// <summary>
/// One part of a model's ragdoll, in the model's space at the bind pose (what the importer made, see <c>Docs/manual/physics/ragdolls.md</c>). It hangs from part <see cref="Parent"/> by a swing-twist joint at
/// <see cref="Anchor"/> whose limits are measured from the bind pose.
/// </summary>
/// <param name="Name">The name of the skeleton's joint the part moves with.</param>
/// <param name="Joint">The index of that joint in the skin.</param>
/// <param name="Parent">The index of the part it hangs from (always before it), -1 for the root.</param>
/// <param name="Shape">What it is shaped like.</param>
/// <param name="Radius">Metres.</param>
/// <param name="Length">Metres, along the part's Y axis.</param>
/// <param name="Mass">Kilograms.</param>
/// <param name="Position">The middle of the part.</param>
/// <param name="Rotation">The part's frame (Y along the bone).</param>
/// <param name="JointPosition">Where the skeleton's joint is at the bind pose.</param>
/// <param name="JointRotation">How the skeleton's joint is turned at the bind pose.</param>
/// <param name="Anchor">Where the joint to the parent is.</param>
/// <param name="TwistAxis">The joint's twist axis (a unit vector).</param>
/// <param name="PlaneAxis">The joint's plane axis (a unit vector at a right angle to the twist axis).</param>
/// <param name="TwistMin">The twist range, radians.</param>
/// <param name="TwistMax">The twist range, radians.</param>
/// <param name="SwingNormal">The half angle of the swing cone about the plane axis, radians.</param>
/// <param name="SwingPlane">The half angle of the swing cone about the axis at a right angle to the twist and plane axes, radians.</param>
public sealed record RagdollPartTemplate(
    string Name,
    int Joint,
    int Parent,
    RagdollPartShape Shape,
    float Radius,
    float Length,
    float Mass,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 JointPosition,
    Quaternion JointRotation,
    Vector3 Anchor,
    Vector3 TwistAxis,
    Vector3 PlaneAxis,
    float TwistMin,
    float TwistMax,
    float SwingNormal,
    float SwingPlane);

/// <summary>The ragdoll of a model: its parts, a parent before its children, and how many joints the skeleton has (the length of the pose arrays <see cref="PhysicsWorld.SetRagdollAnimationPose"/> takes).</summary>
/// <param name="Parts">The parts.</param>
/// <param name="JointCount">The number of joints of the skeleton.</param>
public sealed record RagdollTemplate(IReadOnlyList<RagdollPartTemplate> Parts, int JointCount);

/// <summary>Where a ragdoll puts one joint of the skeleton: in the model's space, as the animation's joint matrices are.</summary>
/// <param name="Joint">The index of the joint in the skin.</param>
/// <param name="Position">Where the joint is.</param>
/// <param name="Rotation">How it is turned.</param>
public readonly record struct RagdollJointPose(int Joint, Vector3 Position, Quaternion Rotation);
