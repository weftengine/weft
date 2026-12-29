using System.Numerics;
using Weft.Physics;

namespace Weft.Editor.Editing;

/// <summary>The physics entities the <i>Create</i> menu of the hierarchy makes: an entity with the components set up for the usual cases (<see cref="EditorProject.CreatePhysics"/>).</summary>
public enum PhysicsPreset
{
    /// <summary>A box that blocks and never moves: floors, walls.</summary>
    StaticBox,

    /// <summary>A box that falls and collides (a dynamic rigidbody with a box collider).</summary>
    BoxBody,

    /// <summary>A sphere that falls and rolls.</summary>
    SphereBody,

    /// <summary>A capsule that falls (a character's body, once its rotation is locked).</summary>
    CapsuleBody,

    /// <summary>A box that blocks nothing and reports what enters it.</summary>
    Trigger,

    /// <summary>A trigger box with a <see cref="Weft.Physics.ForceZone"/> that pushes what enters it.</summary>
    ForceZone,
}

/// <summary>The names and the components of the <see cref="PhysicsPreset"/>s.</summary>
public static class PhysicsPresets
{
    /// <summary>The text of the menu item.</summary>
    public static string LabelOf(PhysicsPreset preset) => preset switch
    {
        PhysicsPreset.StaticBox => "Static box",
        PhysicsPreset.BoxBody => "Box body",
        PhysicsPreset.SphereBody => "Sphere body",
        PhysicsPreset.CapsuleBody => "Capsule body",
        PhysicsPreset.ForceZone => "Force zone",
        _ => "Trigger zone",
    };

    /// <summary>Whether the preset has a <see cref="Rigidbody"/> (a body that moves).</summary>
    public static bool HasRigidbody(PhysicsPreset preset) => preset is PhysicsPreset.BoxBody or PhysicsPreset.SphereBody or PhysicsPreset.CapsuleBody;

    /// <summary>Whether the preset has a <see cref="ForceZone"/>.</summary>
    public static bool HasForceZone(PhysicsPreset preset) => preset == PhysicsPreset.ForceZone;

    /// <summary>The collider of the preset: a unit box, a sphere of radius 0.5, a capsule 2 high with a radius of 0.5, with explicit sizes so that they show as numbers to change.</summary>
    public static Collider ColliderOf(PhysicsPreset preset) => preset switch
    {
        PhysicsPreset.SphereBody => new Collider { Shape = ColliderShape.Sphere, Radius = 0.5f },
        PhysicsPreset.CapsuleBody => new Collider { Shape = ColliderShape.Capsule, Radius = 0.5f, Height = 2f },
        PhysicsPreset.Trigger or PhysicsPreset.ForceZone => new Collider { Shape = ColliderShape.Box, Size = Vector3.One, IsTrigger = true },
        _ => new Collider { Shape = ColliderShape.Box, Size = Vector3.One },
    };
}
