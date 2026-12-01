using System;
using Weft.Reflection;

namespace Weft.Physics;

/// <summary>
/// What a surface does to a body and how heavy a body of it is: friction, restitution, density and a <see cref="Surface"/> name for the game to look up (footsteps, impact effects). Give one to
/// <see cref="BodyDesc.Material"/> and the bodies made from the description take the values; a value set on the description itself wins over the material's. In a game the usual way to get one is
/// <c>assets:load_physics_material</c>, which reads a <c>.wphy</c> document and its parents; the physics library only sees these plain numbers. A material is immutable and can be shared by any number of descriptions.
/// </summary>
[WeftClass]
public sealed partial class PhysicsMaterial : EngineObject
{
    /// <summary>The friction of a body that no material or description gives one.</summary>
    public const float DefaultFriction = 0.5f;

    /// <summary>The largest friction accepted.</summary>
    public const float MaxFriction = 10f;

    /// <summary>The restitution of a body that no material or description gives one.</summary>
    public const float DefaultRestitution = 0f;

    /// <summary>The density, in kilograms per cubic meter, of a body that no material or description gives one (water).</summary>
    public const float DefaultDensity = 1000f;

    /// <summary>The largest density accepted, in kilograms per cubic meter.</summary>
    public const float MaxDensity = 100000f;

    /// <summary>Makes a material.</summary>
    /// <param name="friction">How much the surface grips: 0 to <see cref="MaxFriction"/>.</param>
    /// <param name="restitution">How much of its speed a body keeps when it bounces: 0 to 1.</param>
    /// <param name="density">Kilograms per cubic meter: above 0 and at most <see cref="MaxDensity"/>.</param>
    /// <param name="surface">The name the game looks the surface up by; empty for none.</param>
    /// <exception cref="ValueException">A number is not finite or is out of its range.</exception>
    public PhysicsMaterial(float friction = DefaultFriction, float restitution = DefaultRestitution, float density = DefaultDensity, string surface = "")
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (!(friction >= 0 && friction <= MaxFriction))
        {
            throw new ValueException($"friction must be from 0 to {MaxFriction}, not {friction}");
        }

        if (!(restitution >= 0 && restitution <= 1))
        {
            throw new ValueException($"restitution must be from 0 to 1, not {restitution}");
        }

        if (!(density > 0 && density <= MaxDensity))
        {
            throw new ValueException($"density must be above 0 and at most {MaxDensity}, not {density}");
        }

        Friction = friction;
        Restitution = restitution;
        Density = density;
        Surface = surface;
    }

    /// <summary>How much the surface grips: 0 (ice) to 10; 0.5 by default.</summary>
    [Property]
    public float Friction { get; }

    /// <summary>How much of its speed a body keeps when it bounces: 0 to 1.</summary>
    [Property]
    public float Restitution { get; }

    /// <summary>Kilograms per cubic meter, which with a shape's volume gives a body its mass when the description gives no mass.</summary>
    [Property]
    public float Density { get; }

    /// <summary>The name the game looks the surface up by (<c>physics:get_surface(entity)</c> gives it back for a body); empty when there is none.</summary>
    [Property]
    public string Surface { get; }
}
