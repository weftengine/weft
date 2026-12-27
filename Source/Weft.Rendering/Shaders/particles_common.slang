// What the particle shaders share (Docs/engine/graphics/particles.md): the records the CPU writes and the GPU keeps, and the arithmetic of a particle's motion, which "Particles emit" (to bring a new particle to its age) and
// "Particles simulate" (to move it on by a frame) both use, so that a particle is the same however it got to be where it is.
//
// The particles of every playing emitter live in one pool (`pool`), cut into ranges: a range is the slots of one emitter of one effect instance. A range keeps two lists of the slots that are alive (`lists`, the first
// `budget` words are list 0, the next `budget` list 1) of which one is the current, and a stack of the slots that are free (the third `budget` words); all three are indexed from the range's offset, so a range's lists are as
// long as its capacity. The counters of the ranges are in `ranges`, eight words each (R_* below). Pointers are read where they are used, never kept in a variable (the validator of an older Vulkan SDK rejects that).
#pragma once
#include "common.slang"
#include "particles_noise.slang"

// One particle (GpuParticle mirrors it, 64 bytes). Positions are relative to the instance's anchor (a world space emitter) or to the emitter (a local space one).
struct Particle
{
    float4 positionAge;       // xyz: position; w: age in seconds
    float4 velocityLifetime;  // xyz: velocity in metres per second; w: lifetime in seconds
    float4 shape;             // x: the size it was given, y: rotation in radians, z: spin in radians per second, w: the bits of a number that tells it from its neighbours
    float4 extra;             // x: a random number from 0 to 1 (a flipbook's random frame), yzw: left for what later passes keep
};

// What one range does in this frame (GpuParticleJob mirrors it, 160 bytes). The jobs are in the order the ranges are drawn: far to near.
struct ParticleJob
{
    float4 origin;            // xyz: what the particles' positions are relative to, as an offset from the camera (the anchor, or for a local space emitter the emitter); w: the seconds the frame advances
    float4 emitterPosition;   // xyz: where the emitter is, relative to the anchor (a world space emitter; zero for a local one); w: the instance's age in seconds, at the end of the frame
    float4 rotation;          // the emitter's turn, a quaternion (x, y, z, w)
    float4 scale;             // xyz: the emitter's scale; w: the seconds the new particles are spread over when they are a prewarm (0 when they are not)
    uint4 range;              // x: the range's number in `ranges`; y: the emitter's record in `emitters`; z: the range's capacity; w: JOB_* bits
    uint4 spawn;              // x: how many particles to spawn; y: the number of the first (what their random numbers come from); z: the seed; w: the first spawn thread of this job
    uint4 first;              // x: the first simulation thread of this job; y: the range's offset in the pool; zw: unused
    float4 velocity;          // xyz: the emitter's velocity in metres per second (what a particle inherits); w: the x of the shift
    float4 previous;          // xyz: where the emitter was at the start of the frame, relative to the anchor (new particles are spread along the way from there to emitterPosition); w: the y of the shift
    float4 noise;             // xyz: where the anchor is in the noise's cells, modulo the noise's period (a world space emitter; zero for a local one); w: the z of the shift: what is added to the positions of the particles alive, because the anchor moved in this frame
};

// A baked emitter (GpuEmitter mirrors it, 1728 bytes): twelve rows of its numbers, then the curves of its size and speed over life and the colour gradient, 64 samples of each.
struct ParticleEmitter
{
    float4 rows[12];
    float4 sizeSpeed[32];     // sample i is in element i / 2: xy for an even i, zw for an odd one; x: the size factor, y: the speed factor
    float4 colors[64];        // the gradient's colour (rgba) at each sample
};

// One entry of a range's sort: the key (what the particles are ordered by, an unsigned integer) and the particle's slot.
struct SortEntry
{
    uint key;
    uint slot;
};

// A range that is sorted in this frame (GpuParticleSortJob mirrors it, 32 bytes).
struct ParticleSortJob
{
    uint4 a;                  // x: the job's number in `jobs`; y: where the range's entries start in `sortEntries`; z: the range's capacity made a power of two; w: the number of the range's first block
    uint4 b;                  // x: the number of the range's first thread of a global step; yzw: unused
};

struct ParticlePush
{
    FrameData* frame;
    Particle* pool;
    uint* lists;
    uint* ranges;
    ParticleJob* jobs;
    ParticleEmitter* emitters;
    uint* args;               // the indirect draws of the ranges: five words each (the arguments of an indexed draw)
    SortEntry* sortEntries;   // what the sort works on (the ranges that are sorted, each as long as its capacity made a power of two)
    ParticleSortJob* sortJobs;
    uint budget;              // the pool's size in particles
    uint jobCount;            // the number of jobs (of sort jobs, in the sort's passes)
    uint threads;             // how many threads the pass has work for
    uint job;                 // the job a draw is for
    uint depth;               // the bindless index of the frame's depth
    uint sampler;             // the bindless index of the sampler particle textures are read with
    uint sortK;               // the size of the sorted runs the step of the sort makes (the bitonic stage)
    uint sortJ;               // the distance between the two entries a thread of the step compares
};
[[vk::push_constant]] ConstantBuffer<ParticlePush> push PUSH_SLOT;

// The words of a range's counters in `ranges` (GpuParticleRange mirrors them, 32 bytes).
static const uint R_STRIDE = 8;
static const uint R_OFFSET = 0;
static const uint R_CAPACITY = 1;
static const uint R_ALIVE = 2;     // the particles in the current list
static const uint R_DEAD = 3;      // the free slots on the stack
static const uint R_NEXT = 4;      // the particles the other list has been given in this frame
static const uint R_CURRENT = 5;   // which list is the current one, 0 or 1

static const uint JOB_LOCAL = 1;    // the particles are in the emitter's own space
static const uint JOB_RESET = 2;    // the range starts empty in this frame
static const uint JOB_PREWARM = 4;  // the particles spawned in this frame are a run-in: they are as old as `scale.w` says

// The rows of an emitter record.
static const uint ROW_SHAPE = 0;      // x: the shape (bits), y: radius, z: the cone's half angle, w: the arc
static const uint ROW_SHAPE_SIZE = 1; // xyz: the box's size; w: 1 (bits) for the surface of the shape, 0 for its volume
static const uint ROW_LIFE = 2;       // x, y: the lifetime's range; z, w: the speed's range
static const uint ROW_SIZE = 3;       // x, y: the size's range; z, w: the rotation's range
static const uint ROW_MOTION = 4;     // x, y: the spin's range; z: the drag; w: EMITTER_* bits
static const uint ROW_GRAVITY = 5;    // xyz: the acceleration
static const uint ROW_COLOR = 6;      // rgb: the colour times its intensity; a: its alpha
static const uint ROW_RENDER = 7;     // x: the softness in metres, y: the flipbook's frames per second, z: the blend mode (bits), w: the texture's bindless index (bits), NO_TEXTURE for none
static const uint ROW_FLIPBOOK = 8;   // x: columns (bits), y: rows (bits), z: the facing (bits), w: the stretch
static const uint ROW_FORCES = 9;     // x: the noise's strength, y: its frequency, z: its scroll, w: the inherited velocity
static const uint ROW_MISC = 10;      // x: the emitter's seed (bits), y: the capacity (bits), z: the collision and lighting bits, w: the prewarm span
static const uint ROW_COLLISION = 11; // x: bounce, y: friction, z: lifetime loss, w: radius scale

// The bits of an emitter's ROW_MISC z.
static const uint MISC_DEPTH_COLLISION = 1;
static const uint MISC_LIT = 2;
static const uint MISC_SORT = 4;

static const uint EMITTER_FRAME_OVER_LIFE = 2;
static const uint EMITTER_RANDOM_FRAME = 4;

static const uint SHAPE_POINT = 0;
static const uint SHAPE_SPHERE = 1;
static const uint SHAPE_HEMISPHERE = 2;
static const uint SHAPE_BOX = 3;
static const uint SHAPE_CONE = 4;
static const uint SHAPE_CIRCLE = 5;

static const uint FACING_CAMERA = 0;
static const uint FACING_VELOCITY = 1;
static const uint FACING_HORIZONTAL = 2;

static const uint BLEND_ADDITIVE = 0;
static const uint BLEND_ALPHA = 1;
static const uint BLEND_PREMULTIPLIED = 2;

static const uint NO_TEXTURE = 0xFFFFFFFFu;

float4 emitterRow(uint emitter, uint row)
{
    return push.emitters[emitter].rows[row];
}

// The size factor (x) and the speed factor (y) at a fraction of the particle's life: the table's neighbouring samples, blended.
float2 sizeSpeedAt(uint emitter, float t)
{
    float f = saturate(t) * 63.0;
    uint i = min(uint(f), 62u);
    float k = f - float(i);
    float4 a = push.emitters[emitter].sizeSpeed[i >> 1];
    float4 b = push.emitters[emitter].sizeSpeed[(i + 1u) >> 1];
    float2 va = (i & 1u) != 0u ? a.zw : a.xy;
    float2 vb = ((i + 1u) & 1u) != 0u ? b.zw : b.xy;
    return lerp(va, vb, k);
}

// The gradient's colour at a fraction of the particle's life.
float4 colorAt(uint emitter, float t)
{
    float f = saturate(t) * 63.0;
    uint i = min(uint(f), 62u);
    float k = f - float(i);
    return lerp(push.emitters[emitter].colors[i], push.emitters[emitter].colors[i + 1u], k);
}

// A hash of 32 bits (PCG): the particles' random numbers are made from the seed and the number of the spawn, with integers only, so they are the same on every GPU and in every run.
uint pcg(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

// The k-th random number of a particle, from 0 up to but not including 1.
float random01(uint key, uint k)
{
    return float(pcg(key + k * 0x85EBCA77u) >> 8u) * (1.0 / 16777216.0);
}

float3 rotateByQuaternion(float4 q, float3 v)
{
    float3 t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

// What the job's emitter turns the world's acceleration into: a local space emitter's particles live in the emitter's own axes.
float3 gravityOf(uint job, uint emitter)
{
    float3 gravity = emitterRow(emitter, ROW_GRAVITY).xyz;
    if ((push.jobs[job].range.w & JOB_LOCAL) != 0u)
    {
        float4 q = push.jobs[job].rotation;
        return rotateByQuaternion(float4(-q.xyz, q.w), gravity);
    }

    return gravity;
}

// The acceleration of a particle at `position` (in the job's axes: relative to the anchor, or to the emitter) at `time`, the instance's age: gravity, and the curl noise when the emitter has it. The noise's cells are
// those of the world (the anchor's place in them is the job's, reduced modulo the noise's period on the CPU), so the field does not slide with the camera or the emitter; the scroll moves the pattern along +Y.
float3 particleAcceleration(uint job, uint emitter, float3 position, float time)
{
    float3 acceleration = gravityOf(job, emitter);
    float4 forces = emitterRow(emitter, ROW_FORCES);
    if (forces.x != 0.0)
    {
        float3 cells = push.jobs[job].noise.xyz + position * forces.y;
        cells.y -= fmod(forces.z * forces.y * time, float(NOISE_PERIOD));
        acceleration += curlNoise(cells) * forces.x;
    }

    return acceleration;
}

// Moves a particle on by `dt` seconds under `acceleration` (held over the step). The velocity under an acceleration and drag is exact for any step (v' = a - k v), and so is the distance it covers; the speed-over-life curve scales that distance, at the middle of the step.
void advanceParticle(inout Particle p, uint emitter, float3 acceleration, float dt)
{
    float lifetime = p.velocityLifetime.w;
    float speedFactor = sizeSpeedAt(emitter, (p.positionAge.w + dt * 0.5) / lifetime).y;
    float drag = emitterRow(emitter, ROW_MOTION).z;
    float3 v0 = p.velocityLifetime.xyz;
    float3 v1;
    float3 distance;
    if (drag > 1e-4)
    {
        float decay = exp(-drag * dt);
        float3 terminal = acceleration / drag;
        v1 = terminal + (v0 - terminal) * decay;
        distance = terminal * dt + (v0 - terminal) * ((1.0 - decay) / drag);
    }
    else
    {
        v1 = v0 + acceleration * dt;
        distance = v0 * dt + acceleration * (0.5 * dt * dt);
    }

    p.positionAge.xyz += distance * speedFactor;
    p.positionAge.w += dt;
    p.velocityLifetime.xyz = v1;
    p.shape.y += p.shape.z * dt;
}

// Where a particle is, as an offset from the camera (world axes), and the same in the camera's view space.
float3 particleCameraOffset(uint job, float3 position)
{
    float3 offset = position;
    if ((push.jobs[job].range.w & JOB_LOCAL) != 0u)
        offset = rotateByQuaternion(push.jobs[job].rotation, offset);

    return push.jobs[job].origin.xyz + offset;
}
