using System.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>What an authored <see cref="Collider"/> is shaped like.</summary>
public enum ColliderShape : byte
{
    /// <summary>A box of <see cref="Collider.Size"/>.</summary>
    Box = 0,

    /// <summary>A sphere of <see cref="Collider.Radius"/>.</summary>
    Sphere = 1,

    /// <summary>A capsule standing along Y: <see cref="Collider.Height"/> from end to end, with <see cref="Collider.Radius"/>.</summary>
    Capsule = 2,

    /// <summary>A cylinder standing along Y (wheels, barrels, posts).</summary>
    Cylinder = 3,

    /// <summary>The collision shape a model was imported with (its <c>&lt;Collision kind="…"/&gt;</c> setting): a hull, several hulls, or a triangle mesh (static and kinematic bodies only).</summary>
    Model = 4,
}

/// <summary>
/// A shape that collides, on an entity. With a <see cref="Rigidbody"/> on the entity or above it the shape is part of that body (every collider of a body is merged into one compound shape, each at its own place);
/// with none, the collider is a static body of its own (ground, walls). <see cref="IsTrigger"/> makes it report what is inside it instead of blocking. Every field is made so that 0 is the usual value, which is what a
/// scene file that leaves it out gets: a size of 0 is the size of the model drawn on the entity (1 when there is none). See <c>Docs/manual/physics/rigidbody-and-colliders.md</c>.
/// </summary>
[Component(Local = true)]
public struct Collider
{
    /// <summary>What the collider is shaped like; a box by default.</summary>
    [Property(Category = "Shape")]
    public ColliderShape Shape;

    /// <summary>The full size of a box, in the entity's own space (its scale multiplies it). A side of 0 is the bounds of the model drawn on the entity (a <c>ModelRenderer</c>, or <see cref="Model"/>), and 1 when there is none.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Shape")]
    public Vector3 Size;

    /// <summary>The radius of a sphere, capsule or cylinder. 0 is the bounds of the model drawn on the entity, and 0.5 when there is none.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Shape")]
    public float Radius;

    /// <summary>The height of a capsule (with its caps) or a cylinder. 0 is the height of the bounds of the model drawn on the entity, and 2 (a capsule) or 1 (a cylinder) when there is none.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Shape")]
    public float Height;

    /// <summary>Where the shape's center is from the entity's origin, in the entity's own space. A side that was fitted to the model's bounds is centered on the bounds, and this is added to that.</summary>
    [Property(Step = 0.05, Category = "Shape")]
    public Vector3 Center;

    /// <summary>The shape turned around the entity's origin: Euler angles in degrees, X (pitch), Y (yaw) and Z (roll). A capsule on its side is turned 90 degrees around Z.</summary>
    [Property(Step = 1, Category = "Shape")]
    public Vector3 Rotation;

    /// <summary>The model whose collision shape a <see cref="ColliderShape.Model"/> collider uses, and whose bounds a fitted size takes; 0 is the model of the entity's <c>ModelRenderer</c>.</summary>
    [Property(Category = "Shape", Asset = "model")]
    public uint Model;

    /// <summary>Does not block: reports the bodies that are inside it (<c>PhysicsWorld.SensorEntered</c>) instead. A body whose colliders are all triggers is a sensor.</summary>
    [Property(Category = "Collision")]
    public bool IsTrigger;

    /// <summary>The layer the collider is in, 0 to 13 (<see cref="PhysicsLayers"/>); 0 is the default layer. The layers of a body's colliders are all its body is in.</summary>
    [Property(Min = 0, Max = PhysicsLayers.Count - 1, Category = "Collision")]
    public byte Layer;

    /// <summary>The layers the collider collides with, a bit each (bit 0 is layer 0); 0 is all of them. Two bodies collide when each is in a layer the other collides with.</summary>
    [Property(Category = "Collision")]
    public uint Mask;

    /// <summary>The <c>.wphy</c> surface: friction, restitution, density and surface name. 0 is none (friction 0.5, no bounce, 1000 kg/m^3). A body takes the first collider's that names one.</summary>
    [Property(Category = "Surface", Asset = "physicsmaterial")]
    public uint Material;
}

#pragma warning restore CA1051
