using System.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>
/// Pushes dynamic bodies and characters inside the entity's trigger body (<see cref="Collider"/> with <see cref="Collider.IsTrigger"/>): wind, a lift shaft, zero gravity, mud or water drag, a magnet or a gravity well.
/// The zone uses the trigger body on its entity (from the colliders on the entity and its children) and its collision layers and mask; an entity without a trigger body does nothing (with a one-time warning).
/// Every field defaults to 0 so that an omitted field does nothing; see <c>Docs/manual/physics/force-zones.md</c>.
/// </summary>
[Component(Local = true)]
public struct ForceZone
{
    /// <summary>Constant acceleration in meters per second squared, in the zone entity's own axes: affects light and heavy bodies equally.</summary>
    [Property(Step = 0.5, Category = "Force")]
    public Vector3 Acceleration;

    /// <summary>Target wind velocity in meters per second, in the zone entity's own axes.</summary>
    [Property(Step = 0.5, Category = "Wind")]
    public Vector3 Wind;

    /// <summary>How strongly velocities are drawn toward <see cref="Wind"/>, in 1/s (<c>a = (wind - v) * WindStrength</c>). 0 is no wind.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Wind")]
    public float WindStrength;

    /// <summary>Acceleration in meters per second squared toward the zone entity's origin; negative pushes away. Zero within 1 cm of the origin.</summary>
    [Property(Step = 0.5, Category = "Pull")]
    public float Pull;

    /// <summary>Distance in meters over which <see cref="Pull"/> falls linearly to zero; 0 applies the full pull everywhere in the zone.</summary>
    [Property(Min = 0, Step = 0.5, Category = "Pull")]
    public float PullRange;

    /// <summary>Stops the world's gravity from pulling what is inside, whatever the body's own gravity scale is.</summary>
    [Property(Category = "Gravity")]
    public bool GravityOff;

    /// <summary>Linear drag in 1/s that slows down movement inside the zone.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Drag")]
    public float LinearDrag;

    /// <summary>Angular drag in 1/s that slows down turning inside the zone.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Drag")]
    public float AngularDrag;

    /// <summary>Turns the zone off without removing its component or trigger.</summary>
    [Property(Category = "Zone")]
    public bool Disabled;

    /// <summary>What a force zone starts as when an editor adds it: an upward lift of 15 m/s^2.</summary>
    public static ForceZone Default => new() { Acceleration = new Vector3(0, 15, 0) };
}

#pragma warning restore CA1051
