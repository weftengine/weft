using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Effects;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The CPU side of the particles: for every entity with a <see cref="ParticleEmitter"/> and a <see cref="WorldTransform"/> it keeps one <i>instance</i> of the effect and, each <see cref="Update"/>, works out how many
/// particles each emitter of the effect spawns, from the game time that passed, the emitter's schedule (rate, bursts, delay, duration, loop, prewarm) and how far the entity moved. It does not make or move a particle
/// itself: the renderer does that on the GPU, from the <see cref="ParticleStep"/> that <see cref="TakeSteps"/> hands it. What an instance is, and when it is done, is described in <c>Docs/engine/graphics/particles.md</c>.
/// The session owns the system and updates it with the game's (scaled) time after the world; everything runs on that thread. Scripts reach it through <see cref="EffectLibrary"/> (<c>effects</c>).
/// </summary>
[WeftClass]
public sealed partial class ParticleSystem : EngineObject, IDisposable
{
    private readonly World _world;
    private readonly EffectLibrary _effects;
    private readonly Query<ParticleEmitter, WorldTransform> _emitters;
    private readonly EachAction<ParticleEmitter, WorldTransform> _step;
    private readonly Dictionary<ulong, Instance> _instances = [];
    private readonly List<ulong> _unseen = [];
    private readonly List<(Entity Entity, ulong Key)> _finished = [];
    private readonly List<ParticleStep> _ended = [];
    private uint _tick;
    private double _dt;

    // What the system keeps of one entity's effect between updates, and the step the renderer has not taken yet.
    private sealed class Instance
    {
        public Instance(ulong key, uint effectId, uint revision, EffectAsset effect)
        {
            Key = key;
            Reset(effectId, revision, effect);
        }

        public ulong Key { get; }

        public Entity Entity { get; set; }

        public uint EffectId { get; private set; }

        public uint Revision { get; private set; }

        public EffectAsset Effect { get; set; } = null!;

        public double Age { get; set; }

        public bool Stopped { get; set; }

        public bool Finished { get; set; }

        public double LastSpawnAge { get; set; }

        public double[] Accumulators { get; private set; } = [];

        public double[] DistanceAccumulators { get; private set; } = [];

        public bool HasLastPosition { get; set; }

        public Double3 LastPosition { get; set; }

        public uint LastTick { get; set; }

        // The pending step: what is added to until the renderer takes it.
        public double PendingDt { get; set; }

        public int[] PendingSpawns { get; private set; } = [];

        public Double3 Position { get; set; }

        public Quaternion Rotation { get; set; } = Quaternion.Identity;

        public Vector3 Scale { get; set; } = Vector3.One;

        public Vector3 Velocity { get; set; }

        /// <summary>The instance has had an update of its own (a script can stop an effect before that).</summary>
        public bool Updated { get; set; }

        public bool Started { get; set; }

        public bool Cleared { get; set; }

        public float PrewarmSeconds { get; set; }

        public uint Seed { get; set; }

        /// <summary>A renderer has been handed the instance: it is told when the instance ends.</summary>
        public bool Taken { get; set; }

        /// <summary>Begins the instance again (at its first update, and at a restart): nothing has happened and the particles alive are to be removed.</summary>
        public void Reset(uint effectId, uint revision, EffectAsset effect)
        {
            EffectId = effectId;
            Revision = revision;
            Effect = effect;
            Age = 0;
            Stopped = false;
            Finished = false;
            LastSpawnAge = 0;
            Accumulators = new double[effect.Emitters.Count];
            DistanceAccumulators = new double[effect.Emitters.Count];
            HasLastPosition = false;
            Velocity = Vector3.Zero;
            PendingDt = 0;
            PendingSpawns = new int[effect.Emitters.Count];
            PrewarmSeconds = 0;
            Started = true;
            Cleared = true;
        }
    }

    /// <summary>Makes the system for the entities of <paramref name="world"/>, playing effects <paramref name="effects"/> has. It makes itself the library's <see cref="EffectLibrary.Particles"/>.</summary>
    public ParticleSystem(World world, EffectLibrary effects)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(effects);
        _world = world;
        _effects = effects;
        _emitters = world.Query<ParticleEmitter, WorldTransform>();
        _step = StepInstance;
        effects.Particles = this;
    }

    /// <summary>How many instances are alive: the entities whose effect has started and not ended.</summary>
    [Property]
    public int InstanceCount => _instances.Count;

    /// <summary>The effects <see cref="ParticleEmitter"/>s name.</summary>
    public EffectLibrary Effects => _effects;

    /// <summary>
    /// Which emitters play, for a tool that previews effects (the editor, while it edits): an entity this rejects has no instance (it ends when the filter first rejects it, its particles with it) and begins again from the start
    /// when the filter accepts it again. Null, the usual, lets every emitter play. It is called once for each entity with a <see cref="ParticleEmitter"/> in each <see cref="Update"/>.
    /// </summary>
    public Func<Entity, bool>? Filter { get; set; }

    /// <summary>
    /// Whether an entity whose effect has finished is destroyed when its <see cref="ParticleEmitter.DestroyWhenDone"/> says so (the usual, true). A tool that edits the world sets it false: the effect stays finished, and the entity
    /// stays, until <see cref="Restart"/>.
    /// </summary>
    public bool DestroysFinished { get; set; } = true;

    // ---- Update ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Advances every instance by <paramref name="scaledDelta"/> seconds of game time (what the session's time scale made of the frame's): ages it, counts the particles each emitter spawns, and adds it all to the instance's pending
    /// step. A non-finite or negative delta is 0. An entity that has lost its <see cref="ParticleEmitter"/> (or is gone, or has no <see cref="WorldTransform"/> any more) ends its instance; an instance that has finished
    /// and whose component says <see cref="ParticleEmitter.DestroyWhenDone"/> has its entity destroyed (after the update has gone through the entities).
    /// </summary>
    public void Update(float scaledDelta)
    {
        _dt = float.IsFinite(scaledDelta) && scaledDelta > 0f ? scaledDelta : 0f;
        _tick++;
        _emitters.Each(_step);

        _unseen.Clear();
        foreach ((ulong key, Instance instance) in _instances)
        {
            if (instance.LastTick != _tick)
            {
                _unseen.Add(key);
            }
        }

        foreach (ulong key in _unseen)
        {
            End(key);
        }

        // Entities are destroyed outside the query's iteration; their instances end on the next update (the entity is gone), or now.
        foreach ((Entity entity, ulong key) in _finished)
        {
            if (_world.IsAlive(entity))
            {
                _world.Destroy(entity);
            }

            End(key);
        }

        _finished.Clear();
    }

    private void StepInstance(Entity entity, ref ParticleEmitter component, ref WorldTransform composed)
    {
        WorldTransform placement = composed;
        ulong key = entity.Id;
        EffectAsset? effect = component.Effect == 0 ? null : _effects.Find(component.Effect);
        if (effect is null || Filter is { } filter && !filter(entity))
        {
            return; // nothing to play (or the file does not load, or the filter refuses it): the instance, if there was one, ends below
        }

        uint revision = _effects.RevisionOf(component.Effect);
        double scale = ScaleOf(component);
        if (!_instances.TryGetValue(key, out Instance? instance) || !instance.Updated)
        {
            placement = PlacementOf(entity, placement);
        }

        if (instance is null)
        {
            instance = new Instance(key, component.Effect, revision, effect);
            _instances[key] = instance;
            Begin(instance, placement, scale);
        }
        else if (instance.EffectId != component.Effect || instance.Revision != revision)
        {
            BeginAgain(instance, component.Effect, revision, effect, placement, scale);
        }

        instance.Updated = true;
        instance.LastTick = _tick;
        instance.Entity = entity;
        instance.Effect = effect;
        instance.Seed = component.Seed != 0 ? component.Seed : SeedOf(key);
        if (!IsFinite(placement.Position))
        {
            placement.Position = instance.Position; // a script put it at a place that is none: the effect stays where it was
        }

        Advance(instance, placement, component.Paused ? 0.0 : _dt, scale);
        if (instance.Finished && component.DestroyWhenDone && DestroysFinished)
        {
            _finished.Add((entity, key));
        }
    }

    // The first update of an instance: the position it starts from, and what a prewarming emitter has already spawned.
    private static void Begin(Instance instance, in WorldTransform placement, double scale)
    {
        instance.Position = placement.Position;
        instance.Rotation = placement.Rotation;
        instance.Scale = placement.Scale;
        instance.LastPosition = placement.Position;
        instance.HasLastPosition = IsFinite(placement.Position);
        IReadOnlyList<EmitterDesc> emitters = instance.Effect.Emitters;
        for (int i = 0; i < emitters.Count; i++)
        {
            EmitterDesc emitter = emitters[i];
            float span = emitter.PrewarmSpan;
            if (span <= 0f)
            {
                continue;
            }

            // As if the emitter had run its last span already: the spawns of that span, made at once.
            double period = ParticleSchedule.Period(emitter);
            (_, long bursts) = ParticleSchedule.Cycle(emitter, period - span, period, scale);
            instance.Accumulators[i] += emitter.Rate * scale * span;
            long count = ParticleSchedule.Take(ref instance.Accumulators[i]) + bursts;
            instance.PendingSpawns[i] = (int)Math.Min(count, emitter.Capacity);
            instance.PrewarmSeconds = Math.Max(instance.PrewarmSeconds, span);
        }
    }

    private static double ScaleOf(in ParticleEmitter component) => component.SpawnScale > 0f && float.IsFinite(component.SpawnScale) ? component.SpawnScale : 1.0;

    // The instance of an entity that plays an effect, made now when its first update has not come yet (a script that played an effect and stops it in the same frame).
    private Instance? InstanceOf(Entity entity)
    {
        if (_instances.TryGetValue(entity.Id, out Instance? found))
        {
            return found;
        }

        if (!_world.IsAlive(entity) || !_world.TryGet(entity, out ParticleEmitter component) || component.Effect == 0 || _effects.Find(component.Effect) is not { } effect)
        {
            return null;
        }

        if (!_world.TryGet(entity, out WorldTransform composed))
        {
            return null;
        }

        var instance = new Instance(entity.Id, component.Effect, _effects.RevisionOf(component.Effect), effect) { LastTick = _tick, Entity = entity };
        _instances[entity.Id] = instance;
        Begin(instance, PlacementOf(entity, composed), ScaleOf(component));
        return instance;
    }

    // Where an entity is whose effect begins now. What the transform system composed is all zero for an entity that was made after it ran (an effect played by an animation's event, which comes between the two).
    private WorldTransform PlacementOf(Entity entity, in WorldTransform composed) => _world.Has<Transform>(entity) ? WorldTransform.From(_world.ComputeWorldTransform(entity)) : composed;

    private static void BeginAgain(Instance instance, uint effectId, uint revision, EffectAsset effect, in WorldTransform placement, double scale)
    {
        instance.Reset(effectId, revision, effect);
        Begin(instance, placement, scale);
    }

    private static void Advance(Instance instance, in WorldTransform placement, double dt, double scale)
    {
        IReadOnlyList<EmitterDesc> emitters = instance.Effect.Emitters;
        double from = instance.Age;
        double to = from + dt;

        // How far the emitter moved: what the velocity that particles inherit and the spawns by distance are made of.
        Double3 moved = placement.Position - instance.LastPosition;
        double distance = instance.HasLastPosition ? Math.Sqrt((moved.X * moved.X) + (moved.Y * moved.Y) + (moved.Z * moved.Z)) : 0;
        distance = double.IsFinite(distance) ? distance : 0;
        instance.Velocity = dt > 0 && instance.HasLastPosition ? (Vector3)moved / (float)dt : Vector3.Zero;
        instance.LastPosition = placement.Position;
        instance.HasLastPosition = IsFinite(placement.Position);
        instance.Position = placement.Position;
        instance.Rotation = placement.Rotation;
        instance.Scale = placement.Scale;

        if (dt > 0)
        {
            instance.Age = to;
            instance.PendingDt += dt;
            for (int i = 0; i < emitters.Count; i++)
            {
                EmitterDesc emitter = emitters[i];
                if (instance.Stopped)
                {
                    continue;
                }

                (double seconds, long bursts) = ParticleSchedule.Window(emitter, from, to, scale);
                instance.Accumulators[i] += emitter.Rate * scale * seconds;
                if (emitter.RateOverDistance > 0f && seconds > 0)
                {
                    instance.DistanceAccumulators[i] += emitter.RateOverDistance * scale * distance * (seconds / dt);
                }

                long count = ParticleSchedule.Take(ref instance.Accumulators[i]) + ParticleSchedule.Take(ref instance.DistanceAccumulators[i]) + bursts;
                if (count > 0)
                {
                    instance.PendingSpawns[i] = (int)Math.Min((long)instance.PendingSpawns[i] + Math.Min(count, emitter.Capacity), int.MaxValue);
                    instance.LastSpawnAge = to;
                }
            }
        }

        if (!instance.Finished && IsFinished(instance))
        {
            instance.Finished = true;
        }
    }

    private static bool IsFinite(Double3 position) => double.IsFinite(position.X + position.Y + position.Z);

    // Done: no emitter will spawn again, and the last particle to spawn has died.
    private static bool IsFinished(Instance instance)
    {
        IReadOnlyList<EmitterDesc> emitters = instance.Effect.Emitters;
        for (int i = 0; i < emitters.Count && !instance.Stopped; i++)
        {
            if (!ParticleSchedule.IsOver(emitters[i], instance.Age))
            {
                return false;
            }
        }

        return instance.Age - instance.LastSpawnAge >= instance.Effect.LongestLifetime;
    }

    private void End(ulong key)
    {
        if (!_instances.Remove(key, out Instance? instance) || !instance.Taken)
        {
            return; // no renderer knows of it: on a dedicated server there is never one
        }

        _ended.Add(new ParticleStep(key, instance.Effect, instance.Revision, instance.Position, instance.Rotation, instance.Scale, Vector3.Zero, 0f, (float)instance.Age, false, false, true, 0f, instance.Seed, 0, 0));
    }

    // A seed made from the entity: the same entity plays the same particles, and two entities play different ones.
    private static uint SeedOf(ulong key)
    {
        ulong x = key * 0x9E3779B97F4A7C15UL;
        x ^= x >> 32;
        x *= 0xD6E8FEB86659FD93UL;
        x ^= x >> 32;
        uint seed = (uint)x;
        return seed == 0 ? 1u : seed;
    }

    // ---- Controls -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Plays an effect once at a place: makes an entity with a <see cref="Transform"/> there and a <see cref="ParticleEmitter"/> that destroys it when the effect is done.
    /// </summary>
    /// <param name="effect">An id from <see cref="EffectLibrary"/>.</param>
    /// <param name="position">Where, in the world.</param>
    /// <param name="rotation">How the emitter is turned (an all-zero quaternion is no turn).</param>
    /// <returns>The entity.</returns>
    public Entity Play(uint effect, Double3 position, Quaternion rotation = default)
    {
        Entity entity = _world.CreateEntity();
        Quaternion turn = rotation.LengthSquared() > 0f && float.IsFinite(rotation.LengthSquared()) ? Quaternion.Normalize(rotation) : Quaternion.Identity;
        _world.Set(entity, new Transform(position, turn, Vector3.One));
        _world.Set(entity, new ParticleEmitter { Effect = effect, DestroyWhenDone = true });
        return entity;
    }

    /// <summary>Plays the entity's effect from its start again, removing the particles alive. Does nothing for an entity with no <see cref="ParticleEmitter"/>.</summary>
    public void Restart(Entity entity)
    {
        if (!_world.IsAlive(entity) || !_world.TryGet(entity, out ParticleEmitter component) || component.Effect == 0)
        {
            return;
        }

        if (_instances.TryGetValue(entity.Id, out Instance? instance) && _effects.Find(component.Effect) is { } effect && _world.TryGet(entity, out WorldTransform composed))
        {
            // What was pending belongs to the particles that are cleared: the instance begins again.
            BeginAgain(instance, component.Effect, _effects.RevisionOf(component.Effect), effect, PlacementOf(entity, composed), ScaleOf(component));
        }
    }

    /// <summary>Stops the entity's effect spawning: what is alive plays out. With <paramref name="clear"/> the particles are removed at once. The effect is played again by <see cref="Restart"/>.</summary>
    public void Stop(Entity entity, bool clear = false)
    {
        if (InstanceOf(entity) is not { } instance)
        {
            return;
        }

        instance.Stopped = true;
        if (clear)
        {
            instance.Cleared = true;
            Array.Clear(instance.PendingSpawns);
            instance.PendingDt = 0;
            instance.Finished = true;
        }
        else if (!instance.Finished && IsFinished(instance))
        {
            instance.Finished = true;
        }
    }

    /// <summary>
    /// True from when the entity has a <see cref="ParticleEmitter"/> with an effect until that effect has finished: it has stopped spawning (it does not loop and its time is out, or <see cref="Stop"/> was called) and its last
    /// particle has died. A paused effect is playing.
    /// </summary>
    public bool IsPlaying(Entity entity)
    {
        if (!_world.IsAlive(entity) || !_world.TryGet(entity, out ParticleEmitter component) || component.Effect == 0)
        {
            return false;
        }

        if (_instances.TryGetValue(entity.Id, out Instance? instance))
        {
            return !instance.Finished;
        }

        return _effects.Find(component.Effect) is not null; // its first update is to come
    }

    /// <summary>True when the entity's effect was stopped (<see cref="Stop"/>) and has not been played again (<see cref="Restart"/>, or a change of effect or of its file). False for an entity that plays or has no instance.</summary>
    public bool IsStopped(Entity entity) => _instances.TryGetValue(entity.Id, out Instance? instance) && instance.Stopped;

    /// <summary>Adds to <paramref name="into"/> the entities whose effect has finished: they have an instance that spawns no more and has no particle alive (a stopped one too). They are destroyed by the next <see cref="Update"/> when they say <see cref="ParticleEmitter.DestroyWhenDone"/> and <see cref="DestroysFinished"/> is true.</summary>
    public void FinishedEntities(List<Entity> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        foreach (Instance instance in _instances.Values)
        {
            if (instance.Finished)
            {
                into.Add(instance.Entity);
            }
        }
    }

    // ---- The renderer's side --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Hands the renderer what happened since the last call, and clears it: one <see cref="ParticleStep"/> for every instance that ended and that an earlier call handed out (<see cref="ParticleStep.Ended"/>), then one for every instance alive, also the ones that did
    /// nothing. The spawn counts of the steps are added to <paramref name="spawns"/> (a step has its own run of them, <see cref="ParticleStep.SpawnStart"/> and <see cref="ParticleStep.SpawnCount"/>).
    /// Updates between two calls are merged: their times and spawns are added, the newest placement is kept, and the flags are put together. Calling it after every update gives the same totals as calling it once for all.
    /// </summary>
    /// <param name="into">The list the steps are added to.</param>
    /// <param name="spawns">The list the spawn counts are added to.</param>
    public void TakeSteps(List<ParticleStep> into, List<int> spawns)
    {
        ArgumentNullException.ThrowIfNull(into);
        ArgumentNullException.ThrowIfNull(spawns);
        foreach (ParticleStep ended in _ended)
        {
            into.Add(ended);
        }

        _ended.Clear();
        foreach (Instance instance in _instances.Values)
        {
            int start = spawns.Count;
            spawns.AddRange(instance.PendingSpawns);
            into.Add(new ParticleStep(
                instance.Key,
                instance.Effect,
                instance.Revision,
                instance.Position,
                instance.Rotation,
                instance.Scale,
                instance.Velocity,
                (float)instance.PendingDt,
                (float)instance.Age,
                instance.Started,
                instance.Cleared,
                false,
                instance.PrewarmSeconds,
                instance.Seed,
                start,
                instance.PendingSpawns.Length));
            instance.PendingDt = 0;
            Array.Clear(instance.PendingSpawns);
            instance.Started = false;
            instance.Cleared = false;
            instance.PrewarmSeconds = 0;
            instance.Taken = true;
        }
    }

    /// <summary>Releases the query. The world and the effects are not owned.</summary>
    public void Dispose()
    {
        _emitters.Dispose();
        Destroy();
    }

    /// <summary>Forgets every instance.</summary>
    protected override void OnDestroyed()
    {
        _instances.Clear();
        _ended.Clear();
        if (ReferenceEquals(_effects.Particles, this))
        {
            _effects.Particles = null;
        }
    }
}
