using Weft.Reflection;

namespace Weft.Rendering;

#pragma warning disable CA1051 // components are plain data with public fields

/// <summary>
/// Plays a particle effect (<c>.wfx</c>, see <c>Docs/manual/graphics/particle-effects.md</c>) at the entity: the emitters of the effect spawn particles from the entity's position, turned and carried as the entity is. The entity
/// needs a <see cref="Weft.Ecs.Transform"/>; the effect is played from its start when the component is added and again when the effect changes or its file does. Every field is made so that 0 is the usual value, which is
/// what a scene file that leaves it out gets.
/// </summary>
[Component]
public struct ParticleEmitter
{
    /// <summary>The effect to play: an id from <see cref="EffectLibrary"/> (a scene stores the effect's path). 0 plays nothing.</summary>
    [Property(Asset = "effect", Category = "Effect")]
    public uint Effect;

    /// <summary>True freezes the effect where it is: no particle spawns, ages or moves until it is false again.</summary>
    [Property(Category = "Effect")]
    public bool Paused;

    /// <summary>True destroys the entity when the effect has finished: it does not loop, it has spawned all it will, and its last particle has died. What <c>effects:play</c> sets.</summary>
    [Property(Category = "Effect")]
    public bool DestroyWhenDone;

    /// <summary>A multiplier of how many particles the effect spawns (its rates and its bursts): 2 doubles them, 0.5 halves them. 0 is 1.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Effect")]
    public float SpawnScale;

    /// <summary>Makes the random choices of the particles the same every time the effect plays; 0 gives each entity a seed of its own, made from the entity.</summary>
    [Property(Category = "Effect")]
    public uint Seed;
}

#pragma warning restore CA1051
