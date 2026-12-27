using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Weft.Rendering;

// The records of the particle passes (Shaders/particles_common.slang mirrors them): their sizes and offsets are checked by tests.

/// <summary>
/// One particle in the pool, 64 bytes. Its position is relative to the instance's anchor (a world space emitter) or to the emitter (a local space one). The pool is read and written by the GPU only.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticle
{
    /// <summary>Where the particle is, in metres.</summary>
    public Vector3 Position;

    /// <summary>Seconds since it was born.</summary>
    public float Age;

    /// <summary>Metres per second, in the same axes as <see cref="Position"/>.</summary>
    public Vector3 Velocity;

    /// <summary>How long it lives, in seconds: it dies when <see cref="Age"/> reaches it.</summary>
    public float Lifetime;

    /// <summary>The size it was given at birth (before the size curve), in metres.</summary>
    public float Size;

    /// <summary>The turn of its quad, in radians.</summary>
    public float Rotation;

    /// <summary>How fast it turns, in radians per second.</summary>
    public float Spin;

    /// <summary>Bits from the hash of its spawn that tell it from its neighbours (the bits of a <c>uint</c>).</summary>
    public uint Seed;

    /// <summary>A random number from 0 up to 1, from its spawn: a flipbook's random frame.</summary>
    public float Random;

    /// <summary>Left for what a later pass keeps (the collision's bounce count).</summary>
    public float Reserved0;

    /// <summary>Left for what a later pass keeps.</summary>
    public float Reserved1;

    /// <summary>Left for what a later pass keeps.</summary>
    public float Reserved2;
}

/// <summary>
/// The counters of one range of the pool (a range is the slots of one emitter of one effect instance), 32 bytes, kept on the GPU: the offset and capacity of the range, the particles alive (in the current list), the slots free (on
/// the stack), the particles the other list has been given this frame, and which list is the current. The lists and the stack are in one buffer, indexed from the range's offset.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleRange
{
    /// <summary>The range's first slot in the pool.</summary>
    public uint Offset;

    /// <summary>How many slots the range has: the most particles it holds.</summary>
    public uint Capacity;

    /// <summary>How many particles are alive (the length of the current list).</summary>
    public uint Alive;

    /// <summary>How many slots are free (the height of the free stack).</summary>
    public uint Dead;

    /// <summary>How many particles the frame has put in the list that is not the current (the simulation, then the spawns, add to it).</summary>
    public uint Next;

    /// <summary>Which of the two lists is the current one, 0 or 1.</summary>
    public uint Current;

    /// <summary>Unused.</summary>
    public uint Reserved0;

    /// <summary>Unused.</summary>
    public uint Reserved1;
}

/// <summary>The bits of <see cref="GpuParticleJob.Range"/>'s last word.</summary>
public static class GpuParticleJobFlags
{
    /// <summary>The particles are in the emitter's own space (they move with it).</summary>
    public const uint Local = 1;

    /// <summary>The range starts empty in this frame.</summary>
    public const uint Reset = 2;

    /// <summary>The particles spawned in this frame are a run-in (a prewarm): their ages are spread over <see cref="GpuParticleJob.Scale"/>'s last number.</summary>
    public const uint Prewarm = 4;
}

/// <summary>
/// What one range does in a frame, 112 bytes, written by the CPU into the frame's upload memory: where the particles are drawn from, how much time passes, how many spawn and from what seed. One for each emitter of each
/// instance, in the order they are drawn (far to near).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleJob
{
    /// <summary>xyz: what the particles' positions are relative to, as an offset from the camera (the anchor, or for a local space emitter the emitter); w: the seconds the particles alive advance by.</summary>
    public Vector4 Origin;

    /// <summary>xyz: where the emitter is, relative to the anchor (world space; zero for a local one); w: the instance's age in seconds at the end of the frame.</summary>
    public Vector4 EmitterPosition;

    /// <summary>The emitter's turn, a quaternion (x, y, z, w).</summary>
    public Vector4 Rotation;

    /// <summary>xyz: the emitter's scale; w: the seconds the spawned particles are spread over when they are a prewarm.</summary>
    public Vector4 Scale;

    /// <summary>x: the range's number (its place in the range counters and the draw arguments); y: the emitter's record; z: the range's capacity; w: <see cref="GpuParticleJobFlags"/>.</summary>
    public UInt4 Range;

    /// <summary>x: how many particles spawn; y: the number of the first, which their random numbers come from; z: the seed; w: the number of the first spawn thread of this job.</summary>
    public UInt4 Spawn;

    /// <summary>x: the number of the first simulation thread of this job; y: the range's offset in the pool; zw: unused.</summary>
    public UInt4 First;

    /// <summary>xyz: the emitter's velocity in metres per second (the part <c>inheritVelocity</c> says goes to a new particle); w: the x of the shift of the particles alive (see <see cref="Noise"/>).</summary>
    public Vector4 Velocity;

    /// <summary>xyz: where the emitter was at the start of the frame, relative to the anchor: new particles are spread along the way from there to <see cref="EmitterPosition"/>; w: the y of the shift.</summary>
    public Vector4 Previous;

    /// <summary>xyz: where the anchor is in the curl noise's cells, modulo the noise's period (a world space emitter; zero for a local one); w: the z of the shift: what is added to the positions of the particles alive, because the anchor moved in this frame.</summary>
    public Vector4 Noise;
}

/// <summary>The push constants of every particle pass (<c>particles_common.slang</c>'s <c>ParticlePush</c>), 104 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticlePush
{
    /// <summary>The device address of the frame's <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>The pool of <see cref="GpuParticle"/>s.</summary>
    public ulong Pool;

    /// <summary>The two lists of alive slots and the free stack (three runs of <see cref="Budget"/> words).</summary>
    public ulong Lists;

    /// <summary>The ranges' counters (<see cref="GpuParticleRange"/>).</summary>
    public ulong Ranges;

    /// <summary>The frame's jobs.</summary>
    public ulong Jobs;

    /// <summary>The baked emitters (<see cref="GpuEmitter"/>).</summary>
    public ulong Emitters;

    /// <summary>The indirect draws of the ranges: five words each.</summary>
    public ulong Args;

    /// <summary>What the sort works on: a key and a slot (two words) for each entry of each range that is sorted.</summary>
    public ulong SortEntries;

    /// <summary>The frame's sort jobs (<see cref="GpuParticleSortJob"/>).</summary>
    public ulong SortJobs;

    /// <summary>The pool's size in particles.</summary>
    public uint Budget;

    /// <summary>How many jobs the frame has (how many sort jobs, in the passes of the sort).</summary>
    public uint JobCount;

    /// <summary>How many threads the pass has work for.</summary>
    public uint Threads;

    /// <summary>The job a draw is for.</summary>
    public uint Job;

    /// <summary>The bindless index of the frame's depth (the simulation's collision and a draw read it).</summary>
    public uint Depth;

    /// <summary>The bindless index of the sampler particle textures are read with.</summary>
    public uint Sampler;

    /// <summary>The size of the sorted runs the step of the sort makes (the stage of the bitonic network).</summary>
    public uint SortK;

    /// <summary>The distance between the two entries a thread of a sort step compares.</summary>
    public uint SortJ;
}

/// <summary>A range that is sorted in a frame (<c>particles_common.slang</c>'s <c>ParticleSortJob</c>), 32 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleSortJob
{
    /// <summary>x: the job's number in the frame's jobs; y: where the range's entries start in the sort's buffer; z: the range's capacity made a power of two; w: the number of the range's first block of <see cref="ParticleSorting.BlockSize"/> entries.</summary>
    public UInt4 A;

    /// <summary>x: the number of the range's first thread of a global step of the sort; yzw: unused.</summary>
    public UInt4 B;
}

/// <summary>The size factor and speed factor over a particle's life, two samples to a <see cref="Vector4"/>: 64 samples in 32 elements (sample <c>i</c> is in element <c>i / 2</c>: xy when <c>i</c> is even, zw when it is odd).</summary>
[InlineArray(GpuEmitter.Samples / 2)]
public struct GpuEmitterCurves
{
    private Vector4 _element;
}

/// <summary>The colour gradient over a particle's life, sampled 64 times (linear RGBA, 32 bits a channel).</summary>
[InlineArray(GpuEmitter.Samples)]
public struct GpuEmitterGradient
{
    private Vector4 _element;
}

/// <summary>
/// An emitter baked for the GPU, 1728 bytes (<c>ParticleBake</c> makes it from an <c>EmitterDesc</c>): twelve rows of numbers, then the size and speed curves and the colour gradient as 64 samples each, which are
/// looked at with a linear blend between two neighbours. The rows mix floats and the bits of unsigned integers; <c>particles_common.slang</c> names each. The record is read-only for the passes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuEmitter
{
    /// <summary>The number of samples of each curve and of the gradient.</summary>
    public const int Samples = 64;

    /// <summary>The size of a record in bytes.</summary>
    public const int Size = 1728;

    /// <summary>The place of the texture's bindless index in a record, in bytes (row 7, the last word).</summary>
    public const int TextureOffset = (7 * 16) + 12;

    /// <summary>The <c>uint</c> that says an emitter has no texture.</summary>
    public const uint NoTexture = 0xFFFFFFFFu;

    /// <summary>x: the shape's kind (bits); y: its radius; z: the cone's half angle; w: the arc, in radians.</summary>
    public Vector4 Shape;

    /// <summary>xyz: the box's size; w: 1 (bits) when particles spawn on the shape's surface, 0 inside it.</summary>
    public Vector4 ShapeSize;

    /// <summary>x, y: the lifetime's range in seconds; z, w: the start speed's range.</summary>
    public Vector4 Life;

    /// <summary>x, y: the start size's range; z, w: the start rotation's range in radians.</summary>
    public Vector4 StartSize;

    /// <summary>x, y: the spin's range in radians per second; z: the drag; w: bits (the space, the flipbook's modes).</summary>
    public Vector4 Motion;

    /// <summary>xyz: the acceleration in metres per second squared.</summary>
    public Vector4 Gravity;

    /// <summary>rgb: the colour times its intensity; a: its alpha.</summary>
    public Vector4 Color;

    /// <summary>x: the softness in metres; y: the flipbook's frames per second; z: the blend mode (bits); w: the texture's bindless index (bits), <see cref="NoTexture"/> for none.</summary>
    public Vector4 Render;

    /// <summary>x: the flipbook's columns (bits); y: its rows (bits); z: the facing (bits); w: the stretch.</summary>
    public Vector4 Flipbook;

    /// <summary>x: the noise's strength; y: its frequency; z: its scroll speed; w: the inherited velocity.</summary>
    public Vector4 Forces;

    /// <summary>x: the emitter's seed (bits); y: the capacity (bits); z: bits for the collision, the lighting and the sort; w: the prewarm span in seconds.</summary>
    public Vector4 Misc;

    /// <summary>x: bounce; y: friction; z: lifetime loss; w: radius scale.</summary>
    public Vector4 Collision;

    /// <summary>The size factor (x of each pair) and speed factor (y) over life.</summary>
    public GpuEmitterCurves SizeSpeed;

    /// <summary>The colour gradient.</summary>
    public GpuEmitterGradient Colors;
}
