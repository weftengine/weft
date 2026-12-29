using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Content.Effects;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>What the particles of one range hold, read back from the GPU for tests: the range's counters and the particles alive in it, in the order of the current list.</summary>
internal sealed record ParticleRangeSnapshot(ulong Key, int Emitter, GpuParticleRange Range, GpuParticle[] Particles);

/// <summary>What one frame does for the particles, made by <see cref="ParticleRenderer.Prepare"/> and played by the renderer's passes. There is one for each frame slot, used again and again.</summary>
internal sealed class ParticleFramePlan
{
    /// <summary>The jobs of the frame, one for each range, in the order they are drawn: far to near.</summary>
    public int JobCount { get; set; }

    /// <summary>The device address of the jobs in the frame's upload memory.</summary>
    public ulong JobsAddress { get; set; }

    /// <summary>The threads of the passes that go over every slot (reset, simulate): the sum of the capacities.</summary>
    public uint SlotThreads { get; set; }

    /// <summary>The threads of the emit pass: the sum of the spawn counts.</summary>
    public uint SpawnThreads { get; set; }

    /// <summary>Whether some range starts empty in this frame.</summary>
    public bool AnyReset { get; set; }

    /// <summary>Whether the frame moves or spawns anything (an idle frame only draws).</summary>
    public bool AnyWork { get; set; }

    /// <summary>For each job its range's number in the draw arguments, the blend mode of its emitter and how far its effect is from the camera (squared).</summary>
    public List<(int Range, ParticleBlend Blend, double DistanceSquared)> Draws { get; } = [];

    /// <summary>The baked emitters to copy into the table before the passes read it: the record and where its bytes are in <see cref="Staging"/>.</summary>
    public List<(int Record, ulong Offset)> Uploads { get; } = [];

    /// <summary>The host-visible buffer of this frame slot that holds the bytes of <see cref="Uploads"/>.</summary>
    public GpuBuffer? Staging { get; set; }

    /// <summary>The numbers of the ranges the frame plays, for counting the particles that are alive when the frame has finished.</summary>
    public List<int> RangeNumbers { get; } = [];

    /// <summary>For each of <see cref="RangeNumbers"/> the key of the instance the range belongs to (<see cref="ParticleStep.Key"/>).</summary>
    public List<ulong> RangeKeys { get; } = [];

    /// <summary>The highest range number plus one: how much of the range counters the readback copies.</summary>
    public int RangeSpan { get; set; }

    /// <summary>Whether some emitter bounces its particles off the depth buffer (the simulation then reads it).</summary>
    public bool AnyCollision { get; set; }

    /// <summary>Whether some emitter is lit (the draw then reads the shadow map, the clusters' lights and the probes' atlases).</summary>
    public bool AnyLit { get; set; }

    /// <summary>The ranges that are sorted by depth in this frame (zero when none is).</summary>
    public int SortJobCount { get; set; }

    /// <summary>The device address of the sort jobs in the frame's upload memory.</summary>
    public ulong SortJobsAddress { get; set; }

    /// <summary>The thread groups of the sort's block passes: the blocks of all the sorted ranges.</summary>
    public uint SortBlocks { get; set; }

    /// <summary>The threads of a global step of the sort: a pair of entries each, over all the sorted ranges.</summary>
    public uint SortPairs { get; set; }

    /// <summary>The entries the sort works on: the sorted ranges' capacities, each made a power of two.</summary>
    public long SortEntries { get; set; }

    /// <summary>The largest sorted range's size made a power of two: the sort's dispatches are made for it.</summary>
    public int SortLargest { get; set; }

    /// <summary>Forgets the frame before.</summary>
    public void Clear()
    {
        Draws.Clear();
        Uploads.Clear();
        RangeNumbers.Clear();
        RangeKeys.Clear();
        (JobCount, JobsAddress, SlotThreads, SpawnThreads, RangeSpan) = (0, 0, 0, 0, 0);
        (AnyReset, AnyWork, AnyCollision, AnyLit) = (false, false, false, false);
        (SortJobCount, SortJobsAddress, SortBlocks, SortPairs, SortEntries, SortLargest) = (0, 0, 0, 0, 0, 0);
        Staging = null;
    }
}

/// <summary>
/// The particles' share of one <see cref="SceneRenderer"/>, kept from frame to frame (Docs/engine/graphics/particles.md): the pool of every particle of every playing effect, split into ranges (one for each emitter of
/// each instance, by a first-fit allocator), the counters and lists of the ranges, the table of baked emitters, and what the CPU knows of the instances (which range is whose, where its anchor is, how many particles it has
/// spawned). Each frame it takes the steps the <see cref="ParticleSystem"/> made (<see cref="SceneGather.Particles"/>), starts, restarts and ends instances by them, and writes the jobs that the passes play.
/// The renderer's thread only.
/// </summary>
internal sealed unsafe class ParticleRenderer : IDisposable
{
    /// <summary>The most ranges at once (an effect with three emitters takes three).</summary>
    public const int MaxRanges = 8192;

    /// <summary>The most baked emitters at once, in all the effects that have an instance.</summary>
    public const int MaxEmitterRecords = 1024;

    /// <summary>The largest pool, in particles: the passes dispatch a thread for each slot of each range, in one dimension.</summary>
    public const int MaxBudget = 4_000_000;

    /// <summary>The most particles of a range one draw can have (the index buffer that counts up is as long as six vertices for each).</summary>
    public const int MaxCapacity = EmitterDesc.MaxCapacity;

    /// <summary>How long, in milliseconds, the bake of an effect that no instance plays is kept: an effect that is played again and again (an impact, a muzzle flash) does not read and upload its textures each time.</summary>
    internal long IdleBakeMilliseconds { get; set; } = 10_000;

    /// <summary>How far, in metres, an emitter in world space goes from its anchor before the anchor is moved to it: the particles are relative to the anchor in floats, which at this distance are a tenth of a millimetre apart.</summary>
    private const double AnchorReach = 2000;

    private readonly GraphicsDevice _device;
    private readonly Dictionary<ulong, Instance> _instances = [];
    private readonly Dictionary<EffectAsset, Bake> _bakes = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<int> _freeRanges = new();
    private readonly Stack<int> _freeRecords = new();
    private readonly HashSet<EffectAsset> _warnedDropped = new(ReferenceEqualityComparer.Instance);
    private readonly List<(int Record, GpuEmitter Data)> _pendingRecords = [];
    private readonly GpuBuffer?[] _staging;
    private readonly GpuBuffer?[] _readback;
    private readonly ParticleFramePlan[] _plans;
    private readonly bool[] _recorded; // by slot: its plan was recorded, and its counts are in the slot's readback when the frame is done
    private readonly Dictionary<ulong, int> _aliveByInstance = [];
    private readonly TextureCaps _caps;
    private readonly List<(Instance Instance, ParticleStep Step, double DistanceSquared)> _live = [];
    private readonly List<(int Job, int Padded)> _sorts = [];
    private readonly List<Instance> _ended = [];
    private readonly List<Bake> _idle = [];
    private ParticleRangeAllocator _allocator;
    private int _budget;
    private long _frame;
    private int _alive;
    private int _givenBack; // counts what the instances gave back to the pool and to the table: one that did not fit is tried again only after that

    /// <summary>Makes the state for a renderer whose frames are <paramref name="framesInFlight"/> deep; nothing is put on the GPU until there is something to play.</summary>
    public ParticleRenderer(GraphicsDevice device, int framesInFlight)
    {
        _device = device;
        _caps = new TextureCaps(device.SupportsBc, device.SupportsAstc);
        _staging = new GpuBuffer?[framesInFlight];
        _readback = new GpuBuffer?[framesInFlight];
        _recorded = new bool[framesInFlight];
        _plans = new ParticleFramePlan[framesInFlight];
        for (int i = 0; i < framesInFlight; i++)
        {
            _plans[i] = new ParticleFramePlan();
        }

        _allocator = new ParticleRangeAllocator(1);
        ResetFreeLists();
    }

    /// <summary>The pool of <see cref="GpuParticle"/>s (null before the first frame that plays something).</summary>
    public GpuBuffer? Pool { get; private set; }

    /// <summary>The two lists of alive slots and the free stack of every range: three runs of <see cref="Budget"/> words.</summary>
    public GpuBuffer? Lists { get; private set; }

    /// <summary>The counters of the ranges, <see cref="GpuParticleRange"/> each.</summary>
    public GpuBuffer? Ranges { get; private set; }

    /// <summary>The arguments of the ranges' indirect draws: five words each.</summary>
    public GpuBuffer? Args { get; private set; }

    /// <summary>The table of baked emitters, <see cref="GpuEmitter.Size"/> bytes each.</summary>
    public GpuBuffer? Emitters { get; private set; }

    /// <summary>What the sort works on, made when a frame first sorts and grown when it needs more (null before).</summary>
    public GpuBuffer? SortEntries { get; private set; }

    /// <summary>The index buffer every draw uses: it counts up, so that a vertex's index is its number.</summary>
    public GpuBuffer? Indices { get; private set; }

    /// <summary>The pool's size in particles.</summary>
    public int Budget => _budget;

    /// <summary>The ranges' allocator, for tests.</summary>
    internal ParticleRangeAllocator Allocator => _allocator;

    /// <summary>The particles alive after a frame that has finished (an earlier one than the newest).</summary>
    public int Alive => _alive;

    /// <summary>The particles alive of the instance with the key <paramref name="key"/> (<see cref="ParticleStep.Key"/>, the entity's id), as of a frame that has finished; 0 for an instance that is not in the pool.</summary>
    public int AliveOf(ulong key) => _aliveByInstance.TryGetValue(key, out int alive) ? alive : 0;

    /// <summary>The effect instances that have their particles in the pool, in the last frame.</summary>
    public int Instances { get; private set; }

    /// <summary>The effect instances the last frame left out because they did not fit.</summary>
    public int Dropped { get; private set; }

    // What the CPU knows of one range.
    private struct RangeInfo
    {
        public int Number;
        public int Offset;
        public int Capacity;
        public uint Spawned;
    }

    // One playing instance of an effect.
    private sealed class Instance(ulong key)
    {
        public ulong Key { get; } = key;

        public EffectAsset Effect { get; set; } = null!;

        public Bake? Bake { get; set; }

        public RangeInfo[]? Ranges { get; set; }

        public Double3 Anchor { get; set; }

        /// <summary>Where the emitter was at the last frame: new particles are spread along the way from there to where it is.</summary>
        public Double3 Previous { get; set; }

        public long LastSeen { get; set; }

        /// <summary>The count of what was given back (<see cref="_givenBack"/>) when the instance did not fit, or -1.</summary>
        public int DidNotFit { get; set; } = -1;

        /// <summary>The ranges were given in this frame: they start empty.</summary>
        public bool Fresh { get; set; }
    }

    // An effect baked for the GPU: the record of each of its emitters in the table, and the textures they name. Shared by the instances of the effect, and kept for a while after the last.
    private sealed class Bake(EffectAsset effect)
    {
        public EffectAsset Effect { get; } = effect;

        public int[] Records { get; set; } = [];

        public ParticleTexture?[] Textures { get; set; } = [];

        public int References { get; set; }

        /// <summary>When its last instance ended (<see cref="Environment.TickCount64"/>), while <see cref="References"/> is 0.</summary>
        public long IdleSince { get; set; }
    }

    /// <summary>A texture of an emitter on the GPU: streamed (its slot changes, and the streamer writes it again into the emitter's record) or whole.</summary>
    private sealed class ParticleTexture
    {
        public StreamedTexture? Streamed { get; init; }

        public GpuImage? Image { get; init; }

        public uint Slot { get; init; }
    }

    private sealed class WholeTexture(GraphicsDevice device, GpuImage image, uint slot) : IDisposable
    {
        public void Dispose()
        {
            device.Bindless.RemoveSampledImage(slot);
            image.Dispose();
        }
    }

    // ---- The frame ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes the frame's steps and makes the plan for the passes, or null when nothing is to be drawn (no instance, the setting is off, or the frame is path traced: what the renderer holds of the particles is given back then).
    /// New instances get their ranges (an instance that does not fit is left out and counted), restarted ones are reset, ended ones and ones that are not in the list any more give theirs back; the jobs are written in the
    /// frame's upload memory, far instances first.
    /// </summary>
    public ParticleFramePlan? Prepare(Frame frame, SceneGather gather, Double3 camera, bool enabled, int budget, TextureStreamer? streamer, TextureQuality quality)
    {
        int slot = frame.SlotIndex;
        CompleteReadback(slot);
        if (!enabled)
        {
            ReleaseAll(frame);
            _aliveByInstance.Clear();
            _alive = 0;
            Instances = 0;
            Dropped = 0;
            return null;
        }

        ReleaseIdleBakes(frame, IdleBakeMilliseconds);
        if (gather.Particles.Count == 0 && _instances.Count == 0)
        {
            _aliveByInstance.Clear();
            _alive = 0;
            Instances = 0;
            Dropped = 0;
            return null;
        }

        budget = Math.Clamp(budget, 1, MaxBudget);
        EnsureBuffers(frame, budget);
        _frame++;

        // The instances that ended give their ranges back before the new ones ask for theirs.
        foreach (ParticleStep step in gather.Particles)
        {
            if (step.Ended)
            {
                End(step.Key, frame);
            }
        }

        _live.Clear();
        foreach (ParticleStep step in gather.Particles)
        {
            if (step.Ended || step.Effect is null || !double.IsFinite(step.Position.X + step.Position.Y + step.Position.Z))
            {
                continue; // an instance that was never at a place yet is not in the pool: it begins there when it is
            }

            if (!_instances.TryGetValue(step.Key, out Instance? instance))
            {
                instance = new Instance(step.Key);
                _instances[step.Key] = instance;
            }
            else if (!ReferenceEquals(instance.Effect, step.Effect))
            {
                Teardown(instance, frame);   // the effect was read again: it begins again with what the new file says
            }

            instance.Effect = step.Effect;
            instance.LastSeen = _frame;
            _live.Add((instance, step, DistanceSquared(step.Position, camera)));
        }

        // An instance that is not in the list any more is over.
        _ended.Clear();
        foreach (Instance instance in _instances.Values)
        {
            if (instance.LastSeen != _frame)
            {
                _ended.Add(instance);
            }
        }

        foreach (Instance instance in _ended)
        {
            End(instance.Key, frame);
        }

        // Far to near, a tie by the entity: the same order every frame.
        _live.Sort(static (a, b) =>
        {
            int byDistance = b.DistanceSquared.CompareTo(a.DistanceSquared);
            return byDistance != 0 ? byDistance : a.Step.Key.CompareTo(b.Step.Key);
        });

        ParticleFramePlan plan = _plans[slot];
        plan.Clear();
        int dropped = 0;
        int placed = 0;
        int totalJobs = 0;
        for (int i = _live.Count - 1; i >= 0; i--) // near to far: when the pool is short it is the farthest that are left out
        {
            (Instance instance, ParticleStep step, _) = _live[i];
            if (instance.Ranges is null && !Place(instance, step, frame, streamer, quality, gather))
            {
                dropped++;
                continue;
            }

            placed++;
            totalJobs += instance.Ranges!.Length;
        }

        Instances = placed;
        Dropped = dropped;
        if (placed == 0)
        {
            return null;
        }

        // The jobs.
        FrameAllocation memory = frame.Allocate(totalJobs * sizeof(GpuParticleJob), 16);
        var jobs = (GpuParticleJob*)memory.Memory;
        int job = 0;
        uint slotThreads = 0;
        uint spawnThreads = 0;
        bool anyReset = false;
        bool anyWork = false;
        _sorts.Clear();
        foreach ((Instance instance, ParticleStep step, double distance) in _live)
        {
            if (instance.Ranges is not { } ranges)
            {
                continue;
            }

            bool restart = step.Cleared || step.Started || instance.Fresh;
            instance.Fresh = false;
            if (step.Cleared || step.Started)
            {
                instance.Anchor = step.Position;
                instance.Previous = step.Position;
            }

            float dt = float.IsFinite(step.Dt) && step.Dt > 0f ? step.Dt : 0f;
            Vector3 shift = Vector3.Zero;
            if (dt > 0f && DistanceSquared(step.Position, instance.Anchor) > AnchorReach * AnchorReach)
            {
                shift = (Vector3)(instance.Anchor - step.Position);
                instance.Anchor = step.Position;
            }

            IReadOnlyList<EmitterDesc> emitters = instance.Effect.Emitters;
            ReadOnlySpan<int> spawns = step.SpawnCount == emitters.Count ? step.SpawnsIn(gather.ParticleSpawns) : default;
            Quaternion rotation = step.Rotation.LengthSquared() > 1e-12f && float.IsFinite(step.Rotation.LengthSquared()) ? Quaternion.Normalize(step.Rotation) : Quaternion.Identity;
            Vector3 scale = float.IsFinite(step.Scale.X + step.Scale.Y + step.Scale.Z) ? step.Scale : Vector3.One;
            for (int e = 0; e < ranges.Length; e++)
            {
                EmitterDesc emitter = emitters[e];
                ref RangeInfo range = ref instance.Ranges![e];
                bool local = emitter.Space == EmitterSpace.Local;
                bool reset = restart || step.Cleared;
                if (reset)
                {
                    range.Spawned = 0;
                }

                int count = e < spawns.Length ? Math.Clamp(spawns[e], 0, emitter.Capacity) : 0;
                float span = (step.Started || step.Cleared) && emitter.PrewarmSpan > 0f && count > 0 ? emitter.PrewarmSpan : 0f;
                uint flags = (local ? GpuParticleJobFlags.Local : 0u) | (reset ? GpuParticleJobFlags.Reset : 0u) | (span > 0f ? GpuParticleJobFlags.Prewarm : 0u);
                Vector3 origin = local ? (Vector3)(step.Position - camera) : (Vector3)(instance.Anchor - camera);
                Vector3 relative = local ? Vector3.Zero : (Vector3)(step.Position - instance.Anchor);
                Vector3 previous = local ? Vector3.Zero : (Vector3)(instance.Previous - instance.Anchor);
                Vector3 moved = local ? Vector3.Zero : shift;
                Vector3 velocity = local || !float.IsFinite(step.Velocity.X + step.Velocity.Y + step.Velocity.Z) ? Vector3.Zero : step.Velocity;
                jobs[job] = new GpuParticleJob
                {
                    Origin = new Vector4(origin, dt),
                    EmitterPosition = new Vector4(relative, step.Age),
                    Rotation = new Vector4(rotation.X, rotation.Y, rotation.Z, rotation.W),
                    Scale = new Vector4(scale, span),
                    Range = new UInt4((uint)range.Number, (uint)instance.Bake!.Records[e], (uint)range.Capacity, flags),
                    Spawn = new UInt4((uint)count, range.Spawned, SeedMix(step.Seed, emitter.Seed, e), spawnThreads),
                    First = new UInt4(slotThreads, (uint)range.Offset, 0, 0),
                    Velocity = new Vector4(velocity, moved.X),
                    Previous = new Vector4(previous, moved.Y),
                    Noise = new Vector4(local || emitter.Noise == 0f ? Vector3.Zero : NoiseCells(instance.Anchor, emitter.NoiseFrequency), moved.Z),
                };
                if (!local && emitter.Collision == ParticleCollisionKind.Depth)
                {
                    plan.AnyCollision = true;
                }

                plan.AnyLit |= emitter.Lit;
                if (emitter.Sort == ParticleSort.Depth && range.Capacity > 1)
                {
                    int padded = ParticleSorting.PaddedSize(range.Capacity);
                    _sorts.Add((job, padded));
                    plan.SortLargest = Math.Max(plan.SortLargest, padded);
                }

                plan.RangeNumbers.Add(range.Number);
                plan.RangeKeys.Add(instance.Key);
                plan.RangeSpan = Math.Max(plan.RangeSpan, range.Number + 1);
                plan.Draws.Add((range.Number, emitter.Blend, distance));
                range.Spawned += (uint)count;
                slotThreads += (uint)range.Capacity;
                spawnThreads += (uint)count;
                anyReset |= reset;
                anyWork |= reset || count > 0 || dt > 0f;
                job++;
            }

            instance.Previous = step.Position;
        }

        WriteSortJobs(frame, plan, _sorts);
        plan.JobCount = job;
        plan.JobsAddress = memory.Address;
        plan.SlotThreads = slotThreads;
        plan.SpawnThreads = spawnThreads;
        plan.AnyReset = anyReset;
        plan.AnyWork = anyWork;
        StageRecords(frame, plan);
        RequestTextures(streamer);
        return plan;
    }

    /// <summary>Where the anchor is in the noise's cells, modulo its period, worked out in double precision: what a world space emitter's noise field is seen from (the particles add their own offsets, in floats).</summary>
    internal static Vector3 NoiseCells(Double3 anchor, float frequency)
    {
        static float Wrap(double meters, double frequency) => (float)(((meters * frequency % ParticleSorting.NoisePeriod) + ParticleSorting.NoisePeriod) % ParticleSorting.NoisePeriod);
        return new Vector3(Wrap(anchor.X, frequency), Wrap(anchor.Y, frequency), Wrap(anchor.Z, frequency));
    }

    // The ranges that are sorted get a record each (the job, where their entries are in the sort's buffer, their size, and where their blocks and pairs start in the passes' threads), and the sort's buffer is made large enough.
    private void WriteSortJobs(Frame frame, ParticleFramePlan plan, List<(int Job, int Padded)> sorts)
    {
        if (sorts.Count == 0)
        {
            return;
        }

        FrameAllocation memory = frame.Allocate(sorts.Count * sizeof(GpuParticleSortJob), 16);
        var records = (GpuParticleSortJob*)memory.Memory;
        long entries = 0;
        uint blocks = 0;
        uint pairs = 0;
        for (int i = 0; i < sorts.Count; i++)
        {
            (int job, int padded) = sorts[i];
            records[i] = new GpuParticleSortJob { A = new UInt4((uint)job, (uint)entries, (uint)padded, blocks), B = new UInt4(pairs, 0, 0, 0) };
            entries += padded;
            blocks += (uint)ParticleSorting.Blocks(padded);
            pairs += (uint)(padded / 2);
        }

        plan.SortJobCount = sorts.Count;
        plan.SortJobsAddress = memory.Address;
        plan.SortBlocks = blocks;
        plan.SortPairs = pairs;
        plan.SortEntries = entries;

        ulong bytes = (ulong)entries * 8UL;
        if (SortEntries is null || SortEntries.Size < bytes)
        {
            if (SortEntries is not null)
            {
                frame.Defer(SortEntries);
            }

            SortEntries = _device.CreateBuffer(Math.Max(bytes, 8192UL), BufferUsage.Storage, MemoryKind.DeviceLocal, "Particle sort");
        }
    }

    /// <summary>The frame has been recorded: what it counts of the particles is read back when its slot is used again.</summary>
    public void SetReadback(int slot) => _recorded[slot] = true;

    /// <summary>The readback buffer of a frame slot, made when it is first needed and large enough for the ranges' counters.</summary>
    public GpuBuffer ReadbackFor(int slot)
    {
        return _readback[slot] ??= _device.CreateBuffer((ulong)MaxRanges * (ulong)sizeof(GpuParticleRange), BufferUsage.TransferDestination, MemoryKind.Readback, $"Particle counts {slot}");
    }

    // The frame that used this slot before has finished: the alive counts it copied are summed.
    private void CompleteReadback(int slot)
    {
        if (!_recorded[slot] || _readback[slot] is not { } buffer)
        {
            return;
        }

        _recorded[slot] = false;
        List<int> numbers = _plans[slot].RangeNumbers;
        List<ulong> keys = _plans[slot].RangeKeys;
        ReadOnlySpan<GpuParticleRange> ranges = MemoryMarshal.Cast<byte, GpuParticleRange>(buffer.Read(0, _plans[slot].RangeSpan * sizeof(GpuParticleRange)));
        long alive = 0;
        _aliveByInstance.Clear();
        for (int i = 0; i < numbers.Count; i++)
        {
            int count = (int)Math.Min(ranges[numbers[i]].Alive, int.MaxValue);
            alive += count;
            _aliveByInstance[keys[i]] = _aliveByInstance.GetValueOrDefault(keys[i]) + count;
        }

        _alive = (int)Math.Min(alive, int.MaxValue);
    }

    private static double DistanceSquared(Double3 position, Double3 camera)
    {
        Double3 d = position - camera;
        return (d.X * d.X) + (d.Y * d.Y) + (d.Z * d.Z);
    }

    private static uint SeedMix(uint instanceSeed, uint emitterSeed, int emitter)
    {
        uint h = (instanceSeed * 0x9E3779B1u) ^ (emitterSeed + 0x7F4A7C15u) ^ ((uint)emitter * 0x85EBCA6Bu);
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }

    // ---- Instances ------------------------------------------------------------------------------------------------------------------

    // Takes the instance's baked emitters and a range for each emitter. False when they do not fit: nothing is kept but the baked emitters, and the next frame tries again.
    private bool Place(Instance instance, in ParticleStep step, Frame frame, TextureStreamer? streamer, TextureQuality quality, SceneGather gather)
    {
        if (instance.DidNotFit == _givenBack)
        {
            return false;
        }

        instance.DidNotFit = _givenBack;
        instance.Bake ??= AcquireBake(instance.Effect, frame, streamer, quality, gather);
        if (instance.Bake is null)
        {
            if (_warnedDropped.Add(instance.Effect))
            {
                Log.Warn("Particles", $"An effect instance is not drawn: its {instance.Effect.Emitters.Count} emitters do not fit in the table of {MaxEmitterRecords} baked emitters.");
            }

            return false;
        }

        IReadOnlyList<EmitterDesc> emitters = instance.Effect.Emitters;
        var ranges = new RangeInfo[emitters.Count];
        int taken = 0;
        bool fits = _freeRanges.Count >= emitters.Count;
        for (; fits && taken < ranges.Length; taken++)
        {
            int capacity = emitters[taken].Capacity;
            if (!_allocator.TryAllocate(capacity, out int offset))
            {
                fits = false;
                break;
            }

            ranges[taken] = new RangeInfo { Number = _freeRanges.Pop(), Offset = offset, Capacity = capacity };
        }

        if (!fits)
        {
            for (int i = 0; i < taken; i++)
            {
                _allocator.Free(ranges[i].Offset, ranges[i].Capacity);
                _freeRanges.Push(ranges[i].Number);
            }

            if (_warnedDropped.Add(instance.Effect))
            {
                Log.Warn("Particles", $"An effect instance is not drawn: its emitters need {TotalCapacity(emitters)} particles and the pool of {_budget} has {_allocator.LargestFree} in one run (and {MaxRanges - _freeRanges.Count} of {MaxRanges} ranges are taken). Raise RenderSettings.ParticleBudget or lower the capacity of its emitters.");
            }

            return false;
        }

        instance.DidNotFit = -1;
        instance.Ranges = ranges;
        instance.Anchor = step.Position;
        instance.Previous = step.Position;
        instance.Fresh = true;
        _warnedDropped.Remove(instance.Effect);
        return true;
    }

    private static int TotalCapacity(IReadOnlyList<EmitterDesc> emitters)
    {
        int total = 0;
        foreach (EmitterDesc emitter in emitters)
        {
            total += emitter.Capacity;
        }

        return total;
    }

    // The instance gives back its ranges and its hold on the baked emitters; it is kept (it starts again at its next step).
    private void Teardown(Instance instance, Frame frame)
    {
        instance.DidNotFit = -1;
        _givenBack += instance.Ranges is not null || instance.Bake is not null ? 1 : 0;
        if (instance.Ranges is { } ranges)
        {
            foreach (RangeInfo range in ranges)
            {
                _allocator.Free(range.Offset, range.Capacity);
                _freeRanges.Push(range.Number);
            }

            instance.Ranges = null;
        }

        if (instance.Bake is { } bake)
        {
            ReleaseBake(bake);
            instance.Bake = null;
        }
    }

    private void End(ulong key, Frame frame)
    {
        if (_instances.Remove(key, out Instance? instance))
        {
            Teardown(instance, frame);
        }
    }

    /// <summary>Gives back everything the playing effects hold (the setting is off, or the frame is path traced): the pool stays, empty.</summary>
    public void ReleaseAll(Frame frame)
    {
        foreach (Instance instance in _instances.Values)
        {
            Teardown(instance, frame);
        }

        _instances.Clear();
        ReleaseIdleBakes(frame, 0);
        _warnedDropped.Clear();
        _alive = 0;
        Array.Clear(_recorded);
    }

    // ---- The pool -------------------------------------------------------------------------------------------------------------------

    private void ResetFreeLists()
    {
        _freeRanges.Clear();
        for (int i = MaxRanges - 1; i >= 0; i--)
        {
            _freeRanges.Push(i);
        }

        _freeRecords.Clear();
        for (int i = MaxEmitterRecords - 1; i >= 0; i--)
        {
            _freeRecords.Push(i);
        }
    }

    private void EnsureBuffers(Frame frame, int budget)
    {
        if (Pool is not null && budget == _budget)
        {
            return;
        }

        _givenBack++;

        // A pool of another size: what is in the old one is let go of (the frames that read it finish first), and every instance begins again in the new one.
        foreach (Instance instance in _instances.Values)
        {
            instance.Ranges = null;
        }

        foreach (Bake bake in _bakes.Values)
        {
            ReleaseBakeResources(bake, frame);
        }

        _bakes.Clear();
        foreach (Instance instance in _instances.Values)
        {
            instance.Bake = null;
        }

        _pendingRecords.Clear();
        foreach (GpuBuffer? old in new[] { Pool, Lists })
        {
            if (old is not null)
            {
                frame.Defer(old);
            }
        }

        _budget = budget;
        _allocator = new ParticleRangeAllocator(budget);
        ResetFreeLists();
        Pool = _device.CreateBuffer((ulong)budget * (ulong)sizeof(GpuParticle), BufferUsage.Storage | BufferUsage.TransferSource, MemoryKind.DeviceLocal, "Particle pool");
        Lists = _device.CreateBuffer((ulong)budget * 3UL * sizeof(uint), BufferUsage.Storage | BufferUsage.TransferSource, MemoryKind.DeviceLocal, "Particle lists");
        Ranges ??= _device.CreateBuffer((ulong)MaxRanges * (ulong)sizeof(GpuParticleRange), BufferUsage.Storage | BufferUsage.TransferSource, MemoryKind.DeviceLocal, "Particle ranges");
        Args ??= _device.CreateBuffer((ulong)MaxRanges * 5UL * sizeof(uint), BufferUsage.Storage | BufferUsage.Indirect, MemoryKind.DeviceLocal, "Particle draws");
        Emitters ??= _device.CreateBuffer((ulong)MaxEmitterRecords * GpuEmitter.Size, BufferUsage.Storage | BufferUsage.TransferDestination, MemoryKind.DeviceLocal, "Particle emitters");
        if (Indices is null)
        {
            // The draws number their vertices from 0 and the vertex shader reads the number as the index: six for each particle of the largest range.
            var counting = new uint[MaxCapacity * 6];
            for (uint i = 0; i < counting.Length; i++)
            {
                counting[i] = i;
            }

            Indices = _device.CreateBuffer(MemoryMarshal.AsBytes<uint>(counting), BufferUsage.Index, "Particle indices");
        }
    }

    // ---- Baked emitters ---------------------------------------------------------------------------------------------------------------

    private Bake? AcquireBake(EffectAsset effect, Frame frame, TextureStreamer? streamer, TextureQuality quality, SceneGather gather)
    {
        if (_bakes.TryGetValue(effect, out Bake? shared))
        {
            shared.References++;
            return shared;
        }

        IReadOnlyList<EmitterDesc> emitters = effect.Emitters;
        if (_freeRecords.Count < emitters.Count)
        {
            ReleaseIdleBakes(frame, 0);
            if (_freeRecords.Count < emitters.Count)
            {
                return null;
            }
        }

        var bake = new Bake(effect) { Records = new int[emitters.Count], Textures = new ParticleTexture?[emitters.Count], References = 1 };
        for (int e = 0; e < emitters.Count; e++)
        {
            int record = _freeRecords.Pop();
            bake.Records[e] = record;
            ParticleTexture? texture = LoadTexture(emitters[e], effect, gather, streamer, quality);
            bake.Textures[e] = texture;
            uint index = texture is null ? GpuEmitter.NoTexture : texture.Streamed?.Slot ?? texture.Slot;
            _pendingRecords.Add((record, ParticleBake.Bake(emitters[e], index)));
            texture?.Streamed?.AddReference(Emitters!, (uint)(record * GpuEmitter.Size) + GpuEmitter.TextureOffset);
        }

        _bakes[effect] = bake;
        return bake;
    }

    private ParticleTexture? LoadTexture(EmitterDesc emitter, EffectAsset effect, SceneGather gather, TextureStreamer? streamer, TextureQuality quality)
    {
        if (emitter.Texture.IsEmpty || gather.ParticleTextures is not { } load)
        {
            return null;
        }

        TextureData? data = load(emitter.Texture, _caps);
        if (data is null)
        {
            return null;
        }

        try
        {
            if (streamer?.TryCreate(data, quality) is { } streamed)
            {
                return new ParticleTexture { Streamed = streamed };
            }

            GpuImage image = GpuTextureUpload.Upload(_device, data, quality);
            return new ParticleTexture { Image = image, Slot = _device.Bindless.AddSampledImage(image) };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warn("Particles", $"The texture {emitter.Texture} of an emitter in an effect does not go on the GPU, the emitter draws its dot: {exception.Message}");
            return null;
        }
    }

    private static void ReleaseBake(Bake bake)
    {
        if (--bake.References == 0)
        {
            bake.IdleSince = Environment.TickCount64;
        }
    }

    // Lets go of the bakes that no instance has played for so many milliseconds.
    private void ReleaseIdleBakes(Frame frame, long milliseconds)
    {
        long now = Environment.TickCount64;
        _idle.Clear();
        foreach (Bake bake in _bakes.Values)
        {
            if (bake.References == 0 && now - bake.IdleSince >= milliseconds)
            {
                _idle.Add(bake);
            }
        }

        foreach (Bake bake in _idle)
        {
            _bakes.Remove(bake.Effect);
            ReleaseBakeResources(bake, frame);
        }
    }

    private void ReleaseBakeResources(Bake bake, Frame frame)
    {
        foreach (int record in bake.Records)
        {
            _freeRecords.Push(record);
        }

        foreach (ParticleTexture? texture in bake.Textures)
        {
            if (texture?.Streamed is { } streamed)
            {
                streamed.Owner.Release(streamed, frame.Defer);
            }
            else if (texture?.Image is { } image)
            {
                frame.Defer(new WholeTexture(_device, image, texture.Slot));
            }
        }

        _pendingRecords.RemoveAll(p => Array.IndexOf(bake.Records, p.Record) >= 0);
    }

    // The baked emitters of this frame go to the frame slot's staging buffer, and the plan has the passes copy them into the table.
    private void StageRecords(Frame frame, ParticleFramePlan plan)
    {
        if (_pendingRecords.Count == 0)
        {
            return;
        }

        int slot = frame.SlotIndex;
        GpuBuffer staging = _staging[slot] ??= _device.CreateBuffer((ulong)MaxEmitterRecords * GpuEmitter.Size, BufferUsage.TransferSource, MemoryKind.Upload, $"Particle emitter staging {slot}");
        ulong offset = 0;
        foreach ((int record, GpuEmitter data) in _pendingRecords)
        {
            GpuEmitter copy = data;
            staging.Write(new ReadOnlySpan<byte>(&copy, GpuEmitter.Size), offset);
            plan.Uploads.Add((record, offset));
            offset += GpuEmitter.Size;
        }

        plan.Staging = staging;
        _pendingRecords.Clear();
    }

    // Textures that stream are asked for in full: a particle's texture is small, and how much of the screen it covers is not known to the CPU.
    private void RequestTextures(TextureStreamer? streamer)
    {
        if (streamer is null)
        {
            return;
        }

        foreach (Bake bake in _bakes.Values)
        {
            foreach (ParticleTexture? texture in bake.References > 0 ? bake.Textures : [])
            {
                if (texture?.Streamed is { } streamed)
                {
                    streamer.Request(streamed, streamed.Cap);
                }
            }
        }
    }

    // ---- For tests ------------------------------------------------------------------------------------------------------------------

    /// <summary>The range counters and the alive particles of every instance, read back after the GPU is done (waits for it).</summary>
    internal ParticleRangeSnapshot[] ReadSnapshot()
    {
        _device.WaitIdle();
        var result = new List<ParticleRangeSnapshot>();
        if (Pool is null || Lists is null || Ranges is null)
        {
            return [];
        }

        foreach (Instance instance in _instances.Values)
        {
            if (instance.Ranges is not { } ranges)
            {
                continue;
            }

            for (int e = 0; e < ranges.Length; e++)
            {
                RangeInfo info = ranges[e];
                GpuParticleRange range = MemoryMarshal.Read<GpuParticleRange>(_device.ReadBuffer(Ranges, (ulong)(info.Number * sizeof(GpuParticleRange)), sizeof(GpuParticleRange)));
                var particles = new GpuParticle[range.Alive];
                if (range.Alive > 0)
                {
                    ReadOnlySpan<uint> list = MemoryMarshal.Cast<byte, uint>(_device.ReadBuffer(Lists, (((ulong)range.Current * (ulong)_budget) + (ulong)info.Offset) * sizeof(uint), (int)range.Alive * sizeof(uint)));
                    byte[] bytes = _device.ReadBuffer(Pool, (ulong)info.Offset * (ulong)sizeof(GpuParticle), info.Capacity * sizeof(GpuParticle));
                    ReadOnlySpan<GpuParticle> pool = MemoryMarshal.Cast<byte, GpuParticle>(bytes);
                    for (int i = 0; i < particles.Length; i++)
                    {
                        particles[i] = pool[(int)list[i]];
                    }
                }

                result.Add(new ParticleRangeSnapshot(instance.Key, e, range, particles));
            }
        }

        return [.. result];
    }

    /// <summary>The baked emitters in the table (instances share the bake of an effect), for tests.</summary>
    internal int BakedEffects => _bakes.Count;

    /// <summary>The ranges taken, for tests.</summary>
    internal int RangesInUse => MaxRanges - _freeRanges.Count;

    /// <summary>Gives the GPU resources back; the device is idle.</summary>
    public void Dispose()
    {
        foreach (Bake bake in _bakes.Values)
        {
            foreach (ParticleTexture? texture in bake.Textures)
            {
                if (texture?.Streamed is { } streamed)
                {
                    streamed.Owner.Release(streamed);
                }
                else if (texture?.Image is { } image)
                {
                    _device.Bindless.RemoveSampledImage(texture.Slot);
                    image.Dispose();
                }
            }
        }

        _bakes.Clear();
        _instances.Clear();
        foreach (GpuBuffer? buffer in new[] { Pool, Lists, Ranges, Args, Emitters, Indices, SortEntries })
        {
            buffer?.Dispose();
        }

        foreach (GpuBuffer? buffer in _staging)
        {
            buffer?.Dispose();
        }

        foreach (GpuBuffer? buffer in _readback)
        {
            buffer?.Dispose();
        }
    }
}
