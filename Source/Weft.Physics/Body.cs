using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>
/// An entity that has a body in the physics world (<see cref="PhysicsWorld.AddBody"/>). Removing it, or destroying the entity, removes the body. The fields are for tools and
/// inspectors; code asks the world (<see cref="PhysicsWorld.Pose"/>).
/// </summary>
[Component(Local = true)]
public struct Body
{
    /// <summary>Jolt's id of the body.</summary>
    [Property(Hidden = true)]
    public uint Id;

    /// <summary>A <see cref="MotionKind"/>.</summary>
    [Property(ReadOnly = true)]
    public byte Motion;
}

#pragma warning restore CA1051

/// <summary>What a body was made with, kept so that it can be made again (a hitched attachment gets its body back when it is let go).</summary>
internal sealed class BodySettings
{
    public MotionKind Motion;
    public float Mass;
    public float Friction;
    public float Restitution;
    public float LinearDamping;
    public float AngularDamping;
    public float GravityFactor;
    public uint Layers;
    public uint Mask;
    public bool Sensor;
    public bool Events;
    public bool Authored;
    public bool AllowSleeping;
    public bool Bullet;
    public uint LockedAxes;
    public bool StartAsleep;
    public string Surface = "";
}

/// <summary>What the world keeps for one body.</summary>
internal sealed class BodyRecord
{
    public BodySettings Settings = new();
    public Entity Entity;
    public uint BodyId;
    public MotionKind Motion;
    public bool Sensor;
    public bool Events;
    public bool Authored;

    /// <summary>The entities of the joints that hold this body (<see cref="JointSync"/>), and the pairs of bodies it touches somebody in whose start was delivered: a body that goes ends its own, without a look at all of them.</summary>
    public System.Collections.Generic.HashSet<Entity>? Joints;
    public System.Collections.Generic.HashSet<(uint, uint)>? Contacts;

    /// <summary>For a body that is a part of a ragdoll: the part's index (its <see cref="Entity"/> is the ragdoll's, and the entity has no other record for it); -1 for every other body.</summary>
    public int Part = -1;

    /// <summary>The name of the ragdoll part's joint, for a hit to report.</summary>
    public string? PartName;

    /// <summary>The pose after the last step and before it, in world space (for interpolation).</summary>
    public Double3 CurrentPosition;
    public System.Numerics.Quaternion CurrentRotation;
    public Double3 PreviousPosition;
    public System.Numerics.Quaternion PreviousRotation;
}
