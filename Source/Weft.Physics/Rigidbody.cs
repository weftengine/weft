using System.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>How an authored <see cref="Rigidbody"/> moves. Dynamic is 0 so that a component a scene file leaves the field out of is the usual kind of body.</summary>
public enum RigidbodyMotion : byte
{
    /// <summary>The simulation moves it (forces, gravity, collisions), and its entity's transform follows.</summary>
    Dynamic = 0,

    /// <summary>The game moves it: it follows its entity's transform and pushes dynamic bodies (doors, lifts, animated machines).</summary>
    Kinematic = 1,

    /// <summary>It never moves, though it can still have a mass and a surface for the others to meet.</summary>
    Static = 2,
}

/// <summary>
/// Makes an entity a physical body that moves under the simulation. The shape comes from the <see cref="Collider"/>s on the entity and on its children (without a rigidbody of their own), which are merged into
/// one body; a rigidbody with no collider has no body. A collider with no rigidbody on it or above it is a static body. Every field is made so that 0 is the usual value, which is what a scene file
/// that leaves it out gets: see <c>Docs/manual/physics/rigidbody-and-colliders.md</c>. The body is made when the world runs (Play, a game) and again when the component or a collider of it is set or removed;
/// it is gone when the component or its entity is.
/// </summary>
[Component(Local = true)]
public struct Rigidbody
{
    /// <summary>How the body moves: dynamic (0, the default), kinematic or static.</summary>
    [Property(Category = "Body")]
    public RigidbodyMotion Motion;

    /// <summary>The mass in kilograms of a dynamic body; 0 takes it from the volume of its colliders and their material's density (1000 kg/m^3 without one).</summary>
    [Property(Min = 0, Step = 0.1, Category = "Body")]
    public float Mass;

    /// <summary>The fraction of linear speed lost per second, 0 for none. The engine's own default for a body made in a script is 0.05, and a new component starts with it.</summary>
    [Property(Min = 0, Step = 0.01, Category = "Body")]
    public float LinearDamping;

    /// <summary>The fraction of turning speed lost per second, 0 for none (0.05 on a new component).</summary>
    [Property(Min = 0, Step = 0.01, Category = "Body")]
    public float AngularDamping;

    /// <summary>How much of the world's gravity pulls the body: 0 means 1, the whole of it (so a scene that says nothing has gravity), 0.5 half, negative lifts. For no gravity at all use <see cref="NoGravity"/>.</summary>
    [Property(Step = 0.1, Category = "Gravity")]
    public float GravityScale;

    /// <summary>Gravity does not pull the body (whatever <see cref="GravityScale"/> says).</summary>
    [Property(Category = "Gravity")]
    public bool NoGravity;

    /// <summary>The axes of the world the body cannot move along (flags <c>x</c>, <c>y</c>, <c>z</c>).</summary>
    [Property(Category = "Constraints")]
    public AxisLock LockPosition;

    /// <summary>The axes of the world the body cannot turn around (flags <c>x</c>, <c>y</c>, <c>z</c>): a character that must stay upright locks x and z.</summary>
    [Property(Category = "Constraints")]
    public AxisLock LockRotation;

    /// <summary>The body never goes to sleep, so it keeps being simulated (and writes its transform) even when it has come to rest.</summary>
    [Property(Category = "Simulation")]
    public bool NeverSleep;

    /// <summary>The body starts asleep, where the scene puts it, until something touches it. Only the first time it is made.</summary>
    [Property(Category = "Simulation")]
    public bool StartAsleep;

    /// <summary>Checks the whole path of a fast body instead of its position at each step, so that it cannot tunnel through a thin wall. Costs more.</summary>
    [Property(Category = "Simulation")]
    public bool Bullet;

    /// <summary>Moves the body's center of mass by this much (in its own space) from where the volume of its colliders puts it: a low center keeps a vehicle on its wheels.</summary>
    [Property(Step = 0.05, Category = "Mass")]
    public Vector3 CenterOfMassOffset;

    /// <summary>The velocity in meters per second (the world's axes) the body has when it is made.</summary>
    [Property(Step = 0.1, Category = "Start")]
    public Vector3 InitialLinearVelocity;

    /// <summary>The turning speed in radians per second around the world's axes the body has when it is made.</summary>
    [Property(Step = 0.1, Category = "Start")]
    public Vector3 InitialAngularVelocity;

    /// <summary>What a rigidbody starts as when an editor adds it: dynamic, with the engine's usual damping.</summary>
    public static Rigidbody Default => new() { LinearDamping = 0.05f, AngularDamping = 0.05f };
}

#pragma warning restore CA1051
