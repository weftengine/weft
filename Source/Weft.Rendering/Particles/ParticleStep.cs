using System;
using System.Numerics;
using Weft.Content.Effects;
using Weft.Core.Numerics;

namespace Weft.Rendering;

/// <summary>
/// What one playing effect did since the renderer last asked (<see cref="ParticleSystem.TakeSteps"/>): the session updates several times for each frame that is drawn (or none), and each update adds to the instance's
/// pending step, so a step is the sum of those updates (<see cref="Dt"/> and the spawn counts added, the newest placement, the flags put together). The renderer plays it on the GPU: it clears the instance's particles when
/// <see cref="Cleared"/>, ages and moves the ones alive by <see cref="Dt"/>, then spawns <see cref="SpawnCount"/> numbers of new ones, one count for each emitter of <see cref="Effect"/>, in the list of spawns the step was
/// taken with. An instance is in the list on every frame it lives, also when it did nothing, so that the renderer knows which instances exist.
/// </summary>
/// <param name="Key">What names the instance from one step to the next: the id of its entity.</param>
/// <param name="Effect">The effect it plays (null in a step with <see cref="Ended"/> that has none to name).</param>
/// <param name="Revision">The revision of the effect's file: when it differs from the last step's, the effect was edited (the instance restarts too: <see cref="Cleared"/>).</param>
/// <param name="Position">Where the emitter is in the world, after the step.</param>
/// <param name="Rotation">How the emitter is turned in the world, after the step.</param>
/// <param name="Scale">The emitter's scale in the world, after the step.</param>
/// <param name="Velocity">The emitter's velocity in metres per second over the last update (what <c>inheritVelocity</c> carries).</param>
/// <param name="Dt">The seconds the particles alive age and move in this step: the game time since the last one, 0 while the instance is paused.</param>
/// <param name="Age">The instance's age in seconds at the end of the step (the time since it started, not counting a pause).</param>
/// <param name="Started">The instance began in this step (its first particles are in <see cref="SpawnStart"/>).</param>
/// <param name="Cleared">The instance began again (a restart, a change of effect or of its file) or was cleared: every particle alive is removed before the step is played.</param>
/// <param name="Ended">The instance is gone (its entity was destroyed, its component removed, or its effect is not there): the renderer gives back what it holds. Nothing else of the step counts.</param>
/// <param name="PrewarmSeconds">More than 0 in the first step of an instance that has a prewarming emitter: the longest span (at most the emitter's duration, and its longest lifetime) that emitter's spawns were made for. The spawns of that emitter
/// are to be aged as if they had been made evenly over its <see cref="EmitterDesc.PrewarmSpan"/> before the end of the step.</param>
/// <param name="Seed">The seed of the instance's random choices (the component's, or one made from the entity).</param>
/// <param name="SpawnStart">Where this step's spawn counts start in the list it was taken with.</param>
/// <param name="SpawnCount">How many spawn counts there are, one for each emitter of <see cref="Effect"/> in order.</param>
public readonly record struct ParticleStep(
    ulong Key,
    EffectAsset? Effect,
    uint Revision,
    Double3 Position,
    Quaternion Rotation,
    Vector3 Scale,
    Vector3 Velocity,
    float Dt,
    float Age,
    bool Started,
    bool Cleared,
    bool Ended,
    float PrewarmSeconds,
    uint Seed,
    int SpawnStart,
    int SpawnCount)
{
    /// <summary>The spawn counts of this step: one number for each emitter, from the shared list <paramref name="spawns"/> that the step was taken with.</summary>
    public ReadOnlySpan<int> SpawnsIn(System.Collections.Generic.List<int> spawns)
    {
        ArgumentNullException.ThrowIfNull(spawns);
        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(spawns).Slice(SpawnStart, SpawnCount);
    }
}
