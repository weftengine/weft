using System.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

/// <summary>
/// What a body is made of and how it behaves: the shape, how it moves, its mass, surface and layers. Fill one in and give it to <see cref="PhysicsWorld.AddBody"/>; the same description can make
/// any number of bodies. Where the body is comes from its entity's transform (its scale is applied to the shape).
/// </summary>
[WeftClass(Creatable = true)]
public sealed partial class BodyDesc : EngineObject
{
    // What the description set itself; unset, the material (then the default) answers.
    private float? _density;
    private float? _friction;
    private float? _restitution;

    /// <summary>What it collides as. Required.</summary>
    [Property]
    public PhysicsShape? Shape { get; set; }

    [Property]
    public MotionKind Motion { get; set; } = MotionKind.Dynamic;

    /// <summary>The mass in kilograms of a dynamic body; 0 takes it from the shape's volume and <see cref="Density"/>.</summary>
    [Property]
    public float Mass { get; set; }

    /// <summary>
    /// The surface the body is made of: its <see cref="Friction"/>, <see cref="Restitution"/> and <see cref="Density"/> (and the <see cref="PhysicsMaterial.Surface"/> name, which <see cref="PhysicsWorld.GetSurface"/> gives back)
    /// unless the description sets them itself, which wins. Read when the body is made: changing it later changes no body that exists.
    /// </summary>
    [Property]
    public PhysicsMaterial? Material { get; set; }

    /// <summary>Kilograms per cubic meter, for a body with no <see cref="Mass"/> (water is 1000). What was set, else the <see cref="Material"/>'s, else 1000.</summary>
    [Property]
    public float Density
    {
        get => _density ?? Material?.Density ?? PhysicsMaterial.DefaultDensity;
        set => _density = value;
    }

    /// <summary>How much the surface grips. What was set, else the <see cref="Material"/>'s, else 0.5.</summary>
    [Property]
    public float Friction
    {
        get => _friction ?? Material?.Friction ?? PhysicsMaterial.DefaultFriction;
        set => _friction = value;
    }

    /// <summary>How much of its speed a body keeps when it bounces: 0 to 1. What was set, else the <see cref="Material"/>'s, else 0.</summary>
    [Property]
    public float Restitution
    {
        get => _restitution ?? Material?.Restitution ?? PhysicsMaterial.DefaultRestitution;
        set => _restitution = value;
    }

    /// <summary>The fraction of linear speed lost per second.</summary>
    [Property]
    public float LinearDamping { get; set; } = 0.05f;

    [Property]
    public float AngularDamping { get; set; } = 0.05f;

    /// <summary>1 is the world's gravity, 0 none, negative lifts.</summary>
    [Property]
    public float GravityFactor { get; set; } = 1;

    /// <summary>The collision layers the body is in, a bit each (<see cref="PhysicsLayers"/>).</summary>
    [Property]
    public uint Layers { get; set; } = PhysicsLayers.Default;

    /// <summary>The layers it collides with.</summary>
    [Property]
    public uint Mask { get; set; } = PhysicsLayers.All;

    /// <summary>A sensor does not collide: it reports the bodies inside it (<see cref="PhysicsWorld.SensorEntered"/>).</summary>
    [Property]
    public bool IsSensor { get; set; }

    /// <summary>Report its contacts (<see cref="PhysicsWorld.ContactBegan"/>) and when it wakes or sleeps. Off by default: events cost something for every pair.</summary>
    [Property]
    public bool Events { get; set; }

    [Property]
    public bool AllowSleeping { get; set; } = true;

    /// <summary>Check the whole path of a fast body instead of its position at each step (bullets, fast wheels), so it cannot tunnel through thin walls. Costs more.</summary>
    [Property]
    public bool Bullet { get; set; }

    /// <summary>
    /// Where the center of mass is, in the body's space, when it is not where the shape's volume puts it (a truck's engine and axles are low: <c>(0, 0.9, 0.5)</c>). Unset keeps the shape's.
    /// A vehicle drives well only with a low center.
    /// </summary>
    [Property]
    public Vector3? CenterOfMass { get; set; }

    /// <summary>The axes of the world along which the body cannot move (a platformer's body locked in Z). Locking all three and all three rotations leaves a body that cannot move at all: it becomes kinematic.</summary>
    [Property]
    public AxisLock LockPosition { get; set; }

    /// <summary>The axes of the world the body cannot turn around (a character that must not tip over locks X and Z).</summary>
    [Property]
    public AxisLock LockRotation { get; set; }

    /// <summary>Make the body asleep: it stays where it is until something touches it or <see cref="PhysicsWorld.Wake"/> wakes it. Ignored for a body that does not move by itself.</summary>
    [Property]
    public bool StartAsleep { get; set; }

    [Property]
    public Vector3 LinearVelocity { get; set; }

    [Property]
    public Vector3 AngularVelocity { get; set; }
}
