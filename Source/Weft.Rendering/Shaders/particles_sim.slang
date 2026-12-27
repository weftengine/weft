// The particles' compute passes (Docs/engine/graphics/particles.md). Each is one dispatch over every range the frame plays, with a thread for each slot (reset, simulate), spawn (emit) or range (draw arguments); a
// thread finds its range by a binary search of the jobs' running totals (ParticleJob::first.x or ::spawn.w), which the CPU worked out.
//   particlesReset     a range that starts in this frame gets all its slots on the free stack and its counters at zero;
//   particlesSimulate  every particle alive ages and moves by the frame's time (under gravity, drag and the curl noise, bouncing off the depth buffer when the emitter asks), or dies (its slot goes on the free stack) and is left out of the list the frame builds;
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

// The frame's depth at a pixel as a distance along the view, or 0 where nothing was drawn there (the sky).
float sceneDistanceAt(FrameData* frame, int2 pixel)
{
    float depth = gTextures[push.depth].Load(int3(pixel, 0)).x;
    return depth > 0.0 ? frame->clusterParams.x / depth : 0.0;
}

// The view-space position of the surface the depth buffer shows at a pixel, from its distance along the view.
float3 surfacePointAt(FrameData* frame, int2 pixel, float distance)
{
    float2 ndc = (float2(pixel) + 0.5) * frame->screen.zw * 2.0 - 1.0;
    return float3(ndc * distance / frame->projScale.xy, -distance);
}

// The unit normal of the surface the depth buffer shows around a pixel, in view space and facing the camera: the cross of the vectors to the neighbouring pixels (on each axis the neighbour that is closer in depth, so
// that an edge does not bend the normal), or the direction to the camera where a neighbour sees nothing.
float3 surfaceNormalAt(FrameData* frame, int2 pixel, float3 point)
{
    int2 size = int2(frame->screen.xy);
    float distanceCenter = -point.z;
    float3 best[2];
    for (int axis = 0; axis < 2; axis++)
    {
        int2 step = axis == 0 ? int2(1, 0) : int2(0, 1);
        float3 plus = point;
        float3 minus = point;
        float plusDistance = sceneDistanceAt(frame, clamp(pixel + step, int2(0, 0), size - 1));
        float minusDistance = sceneDistanceAt(frame, clamp(pixel - step, int2(0, 0), size - 1));
        bool plusValid = plusDistance > 0.0;
        bool minusValid = minusDistance > 0.0;
        if (plusValid)
            plus = surfacePointAt(frame, clamp(pixel + step, int2(0, 0), size - 1), plusDistance);
        if (minusValid)
            minus = surfacePointAt(frame, clamp(pixel - step, int2(0, 0), size - 1), minusDistance);

        float3 along = float3(0.0, 0.0, 0.0);
        if (plusValid && (!minusValid || abs(plusDistance - distanceCenter) <= abs(minusDistance - distanceCenter)))
            along = plus - point;
        else if (minusValid)
            along = point - minus;

        best[axis] = along;
    }

    // The screen's y runs down in view space's terms (the projection is made for Vulkan's clip space), so the cross is turned to face the camera below, whichever way it came out.
    float3 normal = cross(best[0], best[1]);
    float lengthSquared = dot(normal, normal);
    float3 toCamera = -normalize(point);
    if (!(lengthSquared > 1e-14))
        return toCamera;

    normal *= rsqrt(lengthSquared);
    return dot(normal, toCamera) < 0.0 ? -normal : normal;
}

// A particle that is behind the surface the depth buffer shows bounces off it: it is put back on the surface along the surface's normal, its velocity is reflected (the part along the normal by `bounce`, the rest kept less
// `friction`) and its life is cut. "Behind" is measured along the surface's normal and has to be less than a thickness (the size of the particle times `radiusScale`, from 5 to 100 cm) plus the way the particle went in
// this step, so that a fast one does not get through between two frames. Not for a particle off the screen or in front of the surface, nor where the frame has no depth. `previousPosition` is where the particle was before
// the step. Returns true when it bounced.
bool collideWithDepth(inout Particle p, uint job, uint emitter, float3 previousPosition)
{
    FrameData* frame = push.frame;
    float3 offset = particleCameraOffset(job, p.positionAge.xyz);
    float3 view = mul(float4(offset, 1.0), frame->view).xyz;
    float near = frame->clusterParams.x;
    if (view.z > -near)
        return false;

    float2 ndc = view.xy * frame->projScale.xy / -view.z;
    float2 pixelPosition = (ndc * 0.5 + 0.5) * frame->screen.xy;
    if (!(pixelPosition.x >= 0.0 && pixelPosition.y >= 0.0 && pixelPosition.x < frame->screen.x && pixelPosition.y < frame->screen.y))
        return false;

    int2 pixel = int2(pixelPosition);
    float sceneDistance = sceneDistanceAt(frame, pixel);
    if (!(sceneDistance > 0.0))
        return false;

    float4 collision = emitterRow(emitter, ROW_COLLISION);
    float t = p.positionAge.w / p.velocityLifetime.w;
    float size = p.shape.x * sizeSpeedAt(emitter, t).x;
    float reach = clamp(collision.w * size, 0.05, 1.0) + length(p.positionAge.xyz - previousPosition);
    float distance = -view.z;
    float gap = distance - sceneDistance;   // along the view; the depth along the normal is at most this
    if (!(gap > 0.0 && gap < reach * 4.0))
        return false;

    // The surface's point at the pixel's centre and its normal there: the plane the particle is measured against (a plane through the centre is exact however far from the centre the particle is in the pixel).
    float3 surface = surfacePointAt(frame, pixel, sceneDistance);
    float3 normalView = surfaceNormalAt(frame, pixel, surface);
    float depthBelow = dot(view - surface, normalView);   // negative: the particle is behind the surface
    if (!(depthBelow < 0.0 && -depthBelow < reach))
        return false;

    float3 normal = mul(frame->view, float4(normalView, 0.0)).xyz;   // the view's rotation is orthonormal: its transpose, which is what mul(matrix, vector) multiplies by, turns a view-space vector back
    p.positionAge.xyz += normal * (0.002 - depthBelow);

    float3 velocity = p.velocityLifetime.xyz;
    float along = dot(velocity, normal);
    if (along < 0.0)
    {
        // A particle that arrives slowly comes to rest instead of bouncing in place.
        float bounce = -along < 0.2 ? 0.0 : collision.x;
        p.velocityLifetime.xyz = (velocity - normal * along) * (1.0 - collision.y) - normal * (along * bounce);
    }

    p.positionAge.w += collision.z * p.velocityLifetime.w;
    return true;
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
    p.positionAge.xyz += float3(push.jobs[job].velocity.w, push.jobs[job].previous.w, push.jobs[job].noise.w);   // the anchor moved (only in a frame that advances)
    bool dies = p.positionAge.w + dt >= p.velocityLifetime.w;

    if (!dies && dt > 0.0)
    {
        uint emitter = push.jobs[job].range.y;
        float3 previousPosition = p.positionAge.xyz;
        bool collides = (push.jobs[job].range.w & JOB_LOCAL) == 0u && (asuint(emitterRow(emitter, ROW_MISC).z) & MISC_DEPTH_COLLISION) != 0u;

        float time = push.jobs[job].emitterPosition.w - dt * 0.5;
        advanceParticle(p, emitter, particleAcceleration(job, emitter, p.positionAge.xyz, time), dt);
        if (collides)
            collideWithDepth(p, job, emitter, previousPosition);

        dies = p.positionAge.w >= p.velocityLifetime.w;
        if (!dies)
            push.pool[offset + slot] = p;
    }

    if (dies)
    {
        // It has lived its life: the slot is free again.
        uint top;
        InterlockedAdd(push.ranges[range + R_DEAD], 1u, top);
        push.lists[2u * push.budget + offset + top] = slot;
        return;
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
        // The emitter was somewhere along its way from where it was at the start of the frame to where it is now when the particle was born (a new particle's place in the frame's time, from the start: 1 - age / dt), and
        // the particle starts with the share of the emitter's velocity that the effect says.
        float4 q = push.jobs[job].rotation;
        float along = (float(spawnIndex) + 0.5) / count;
        float3 emitterAt = lerp(push.jobs[job].previous.xyz, push.jobs[job].emitterPosition.xyz, along);
        start = emitterAt + rotateByQuaternion(q, start);
        velocity = rotateByQuaternion(q, velocity) + push.jobs[job].velocity.xyz * emitterRow(emitter, ROW_FORCES).w;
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
        float step = age / float(steps);
        float born = push.jobs[job].emitterPosition.w - age;
        for (uint i = 0u; i < steps; i++)
            advanceParticle(p, emitter, particleAcceleration(job, emitter, p.positionAge.xyz, born + (float(i) + 0.5) * step), step);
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
