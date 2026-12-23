// The particles' compute passes (Docs/engine/graphics/particles.md). Each is one dispatch over every range the frame plays, with a thread for each slot (reset, simulate), spawn (emit) or range (draw arguments); a
// thread finds its range by a binary search of the jobs' running totals (ParticleJob::first.x or ::spawn.w), which the CPU worked out.
//   particlesReset     a range that starts in this frame gets all its slots on the free stack and its counters at zero;
//   particlesSimulate  every particle alive ages and moves by the frame's time, or dies (its slot goes on the free stack) and is left out of the list the frame builds;
//   particlesEmit      every new particle takes a free slot, is made from the emitter's shape and ranges (random numbers from the hash of the seed and the spawn's number) and brought to its age;
//   particlesArgs      the list the frame built becomes the current one, and the range's draw gets its vertex count.
#include "particles_common.slang"

// The job whose threads include `thread`: the last one that starts at or before it, by the running total the pass is told (the capacities for reset and simulate, the spawn counts for emit).
uint findJob(uint thread, bool bySpawn)
{
    uint low = 0;
    uint high = push.jobCount;
    while (high - low > 1u)
    {
        uint middle = (low + high) >> 1;
        uint start = bySpawn ? push.jobs[middle].spawn.w : push.jobs[middle].first.x;
        if (start <= thread)
            low = middle;
        else
            high = middle;
    }

    return low;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void particlesReset(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.threads)
        return;

    uint job = findJob(id.x, false);
    if ((push.jobs[job].range.w & JOB_RESET) == 0u)
        return;

    uint slot = id.x - push.jobs[job].first.x;
    uint capacity = push.jobs[job].range.z;
    uint offset = push.jobs[job].first.y;

    // The free stack is popped from its top: the first slot to be given out is slot 0, so a range fills from its start.
    push.lists[2u * push.budget + offset + slot] = capacity - 1u - slot;
    if (slot == 0u)
    {
        uint range = push.jobs[job].range.x * R_STRIDE;
        push.ranges[range + R_OFFSET] = offset;
        push.ranges[range + R_CAPACITY] = capacity;
        push.ranges[range + R_ALIVE] = 0u;
        push.ranges[range + R_DEAD] = capacity;
        push.ranges[range + R_NEXT] = 0u;
        push.ranges[range + R_CURRENT] = 0u;
    }
}

[shader("compute")]
[numthreads(64, 1, 1)]
void particlesSimulate(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.threads)
        return;

    uint job = findJob(id.x, false);
    uint range = push.jobs[job].range.x * R_STRIDE;
    uint listIndex = id.x - push.jobs[job].first.x;
    if (listIndex >= push.ranges[range + R_ALIVE])
        return;

    uint offset = push.jobs[job].first.y;
    uint current = push.ranges[range + R_CURRENT];
    uint slot = push.lists[current * push.budget + offset + listIndex];
    Particle p = push.pool[offset + slot];
    float dt = push.jobs[job].origin.w;

    if (p.positionAge.w + dt >= p.velocityLifetime.w)
    {
        // It has lived its life: the slot is free again.
        uint top;
        InterlockedAdd(push.ranges[range + R_DEAD], 1u, top);
        push.lists[2u * push.budget + offset + top] = slot;
        return;
    }

    if (dt > 0.0)
    {
        uint emitter = push.jobs[job].range.y;
        advanceParticle(p, emitter, gravityOf(job, emitter), dt);
        push.pool[offset + slot] = p;
    }

    uint next;
    InterlockedAdd(push.ranges[range + R_NEXT], 1u, next);
    push.lists[(1u - current) * push.budget + offset + next] = slot;
}

// Where a new particle starts, in the emitter's own axes (y up), and the way it goes: the shape's point and a unit direction.
void sampleShape(uint emitter, uint key, out float3 position, out float3 direction)
{
    float4 shape = emitterRow(emitter, ROW_SHAPE);
    float4 sizeRow = emitterRow(emitter, ROW_SHAPE_SIZE);
    uint kind = asuint(shape.x);
    float radius = shape.y;
    float angle = shape.z;
    float arc = shape.w;
    bool surface = asuint(sizeRow.w) != 0u;
    float u0 = random01(key, 8u);
    float u1 = random01(key, 9u);
    float u2 = random01(key, 10u);
    float u3 = random01(key, 11u);

    position = float3(0.0, 0.0, 0.0);
    direction = float3(0.0, 1.0, 0.0);
    float azimuth = arc * u0;
    float cosAzimuth = cos(azimuth);
    float sinAzimuth = sin(azimuth);

    if (kind == SHAPE_POINT || kind == SHAPE_SPHERE || kind == SHAPE_HEMISPHERE)
    {
        // A point on the unit sphere (all of it, or the upper half), going outward; a point has no radius.
        float cosTheta = kind == SHAPE_HEMISPHERE ? u1 : 1.0 - 2.0 * u1;
        float sinTheta = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
        float azimuthAll = kind == SHAPE_POINT ? 6.28318531 * u0 : azimuth;
        direction = float3(sinTheta * cos(azimuthAll), cosTheta, sinTheta * sin(azimuthAll));
        float distance = kind == SHAPE_POINT ? 0.0 : (surface ? radius : radius * pow(u2, 1.0 / 3.0));
        position = direction * distance;
    }
    else if (kind == SHAPE_BOX)
    {
        float3 size = sizeRow.xyz;
        float3 inside = float3(u0, u1, u2) - 0.5;
        position = inside * size;
        if (surface)
        {
            // One of the six faces, by its share of the area, then a point on it.
            float areaX = size.y * size.z;
            float areaY = size.x * size.z;
            float areaZ = size.x * size.y;
            float pick = u3 * (areaX + areaY + areaZ);
            float side = random01(key, 12u) < 0.5 ? -0.5 : 0.5;
            if (pick < areaX)
                position.x = side * size.x;
            else if (pick < areaX + areaY)
                position.y = side * size.y;
            else
                position.z = side * size.z;
        }
    }
    else if (kind == SHAPE_CONE)
    {
        float ring = surface ? radius : radius * sqrt(u1);
        position = float3(ring * cosAzimuth, 0.0, ring * sinAzimuth);
        float cosTilt = lerp(1.0, cos(angle), u2);
        float sinTilt = sqrt(max(0.0, 1.0 - cosTilt * cosTilt));
        direction = float3(sinTilt * cosAzimuth, cosTilt, sinTilt * sinAzimuth);
    }
    else
    {
        // A circle: a ring or a disc in the horizontal plane, going outward.
        float ring = surface ? radius : radius * sqrt(u1);
        position = float3(ring * cosAzimuth, 0.0, ring * sinAzimuth);
        direction = float3(cosAzimuth, 0.0, sinAzimuth);
    }
}

[shader("compute")]
[numthreads(64, 1, 1)]
void particlesEmit(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.threads)
        return;

    uint job = findJob(id.x, true);
    uint spawnIndex = id.x - push.jobs[job].spawn.w;
    float count = float(push.jobs[job].spawn.x);
    uint emitter = push.jobs[job].range.y;
    uint key = pcg(push.jobs[job].spawn.z + (push.jobs[job].spawn.y + spawnIndex) * 0x9E3779B1u);

    float4 lifeRow = emitterRow(emitter, ROW_LIFE);
    float lifetime = lerp(lifeRow.x, lifeRow.y, random01(key, 0u));

    // How long ago it was born: spread evenly over the frame's time, or over the span of a run-in. One that would be dead by now is not made.
    float span = push.jobs[job].scale.w;
    float age = (push.jobs[job].range.w & JOB_PREWARM) != 0u && span > 0.0
        ? span * (float(spawnIndex) + 0.5) / count
        : push.jobs[job].origin.w * (1.0 - (float(spawnIndex) + 0.5) / count);
    if (age >= lifetime)
        return;

    // A slot from the free stack (the stack's count is taken first, and given back when there was none: only emit pops, so no slot is lost).
    uint range = push.jobs[job].range.x * R_STRIDE;
    uint capacity = push.jobs[job].range.z;
    uint was;
    InterlockedAdd(push.ranges[range + R_DEAD], 0xFFFFFFFFu, was);
    if (was == 0u || was > capacity)
    {
        InterlockedAdd(push.ranges[range + R_DEAD], 1u);
        return;
    }

    uint offset = push.jobs[job].first.y;
    uint slot = push.lists[2u * push.budget + offset + was - 1u];

    float3 start;
    float3 direction;
    sampleShape(emitter, key, start, direction);
    float3 scale = push.jobs[job].scale.xyz;
    start *= scale;
    float speed = lerp(lifeRow.z, lifeRow.w, random01(key, 1u));
    float3 velocity = direction * speed;
    float4 sizeRow = emitterRow(emitter, ROW_SIZE);
    float4 motionRow = emitterRow(emitter, ROW_MOTION);

    if ((push.jobs[job].range.w & JOB_LOCAL) == 0u)
    {
        float4 q = push.jobs[job].rotation;
        start = push.jobs[job].emitterPosition.xyz + rotateByQuaternion(q, start);
        velocity = rotateByQuaternion(q, velocity);
    }

    Particle p;
    p.positionAge = float4(start, 0.0);
    p.velocityLifetime = float4(velocity, lifetime);
    p.shape = float4(
        lerp(sizeRow.x, sizeRow.y, random01(key, 2u)) * (scale.x + scale.y + scale.z) * (1.0 / 3.0),
        lerp(sizeRow.z, sizeRow.w, random01(key, 3u)),
        lerp(motionRow.x, motionRow.y, random01(key, 4u)),
        asfloat(pcg(key ^ 0xA511E9B3u)));
    p.extra = float4(random01(key, 6u), 0.0, 0.0, 0.0);

    if (age > 0.0)
    {
        // Brought to its age in steps of about a tenth of a second (a single one when it is young): the curves of its life are looked at along the way.
        uint steps = clamp(uint(ceil(age * 10.0)), 1u, 16u);
        float3 gravity = gravityOf(job, emitter);
        for (uint i = 0u; i < steps; i++)
            advanceParticle(p, emitter, gravity, age / float(steps));
    }

    push.pool[offset + slot] = p;
    uint current = push.ranges[range + R_CURRENT];
    uint next;
    InterlockedAdd(push.ranges[range + R_NEXT], 1u, next);
    push.lists[(1u - current) * push.budget + offset + next] = slot;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void particlesArgs(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.jobCount)
        return;

    uint rangeNumber = push.jobs[id.x].range.x;
    uint range = rangeNumber * R_STRIDE;
    uint alive = push.ranges[range + R_NEXT];
    push.ranges[range + R_ALIVE] = alive;
    push.ranges[range + R_NEXT] = 0u;
    push.ranges[range + R_CURRENT] = 1u - push.ranges[range + R_CURRENT];

    // The draw: six vertices (two triangles) for each particle, from the start of the index buffer, which counts up.
    uint args = rangeNumber * 5u;
    push.args[args] = 6u * alive;
    push.args[args + 1u] = 1u;
    push.args[args + 2u] = 0u;
    push.args[args + 3u] = 0u;
    push.args[args + 4u] = 0u;
}
