// Sorting the particles by depth (Docs/engine/graphics/particles.md): for every range whose emitter says `sort="depth"`, the list of alive particles is put in order from the farthest from the camera to the nearest, so that
// blending them draws the near ones over the far ones. A bitonic sort over the whole frame's sorted ranges at once, in three kernels that the CPU strings together:
//   particlesSortLocal  each thread group takes a block of 1024 entries of a range, finds the particles' distances, and sorts the block in shared memory (the stages of the network up to the block's size);
//   particlesSortStep   one step of a later stage, between entries that are 1024 or more apart, in the global buffer (a thread for each pair);
//   particlesSortMerge  the steps of a later stage that are closer than that, again in shared memory, a block at a time; the last stage of a range writes the slots back to its list.
// A range with no more than 1024 alive particles is sorted by the first kernel alone and written back from it. What a range sorts is its alive count made a power of two (the padding sorts last), known on the GPU, so
// a range with few particles costs a few threads however large its capacity is: the CPU makes the dispatches for the largest capacity, and the threads of a range that has no work for them return at once.
#include "particles_common.slang"

static const uint SORT_BLOCK = 1024;   // the entries one thread group sorts in shared memory
static const uint SORT_THREADS = 512;  // a thread takes two of them
static const uint SORT_EMPTY = 0xFFFFFFFFu;

groupshared uint gKeys[SORT_BLOCK];
groupshared uint gSlots[SORT_BLOCK];

// The sort job whose blocks (or, for the steps, pairs) include `value`: the last one that starts at or before it.
uint findSortJob(uint value, bool byPair)
{
    uint low = 0;
    uint high = push.jobCount;
    while (high - low > 1u)
    {
        uint middle = (low + high) >> 1;
        uint start = byPair ? push.sortJobs[middle].b.x : push.sortJobs[middle].a.w;
        if (start <= value)
            low = middle;
        else
            high = middle;
    }

    return low;
}

// How many entries a range with `alive` particles sorts: the next power of two.
uint sortSize(uint alive)
{
    return alive <= 1u ? 1u : 1u << (firstbithigh(alive - 1u) + 1u);
}

// The key of a particle: smaller is farther from the camera. The distance along the view is a positive float, whose bits order like the number; the bits' complement reverses that. The key is never SORT_EMPTY.
uint sortKeyOf(uint job, Particle p)
{
    float distance = -mul(float4(particleCameraOffset(job, p.positionAge.xyz), 1.0), push.frame->view).z;
    return ~asuint(clamp(distance, 1e-6, 3.0e38));
}

// One compare-exchange of the network between two entries of the group's shared memory, in the direction its stage says.
void sortShared(uint i, uint l, bool ascending)
{
    uint keyI = gKeys[i];
    uint keyL = gKeys[l];
    if (ascending ? keyI > keyL : keyI < keyL)
    {
        gKeys[i] = keyL;
        gKeys[l] = keyI;
        uint slot = gSlots[i];
        gSlots[i] = gSlots[l];
        gSlots[l] = slot;
    }
}

[shader("compute")]
[numthreads(512, 1, 1)]
void particlesSortLocal(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    uint t = thread.x;
    uint sortJob = findSortJob(group.x, false);
    uint job = push.sortJobs[sortJob].a.x;
    uint range = push.jobs[job].range.x * R_STRIDE;
    uint alive = push.ranges[range + R_ALIVE];
    uint n = sortSize(alive);
    uint base = (group.x - push.sortJobs[sortJob].a.w) * SORT_BLOCK;
    if (n < 2u || base >= n)
        return;

    uint offset = push.jobs[job].first.y;
    uint current = push.ranges[range + R_CURRENT];
    uint local = min(n, SORT_BLOCK);
    for (uint e = t; e < local; e += SORT_THREADS)
    {
        uint key = SORT_EMPTY;
        uint slot = 0u;
        if (base + e < alive)
        {
            slot = push.lists[current * push.budget + offset + base + e];
            key = sortKeyOf(job, push.pool[offset + slot]);
        }

        gKeys[e] = key;
        gSlots[e] = slot;
    }

    // The stages of the network up to the block's size. The last of them, when the range is larger than a block, runs in opposite directions in neighbouring blocks, which is what the stages after it start from.
    for (uint k = 2u; k <= local; k <<= 1)
    {
        for (uint j = k >> 1; j > 0u; j >>= 1)
        {
            GroupMemoryBarrierWithGroupSync();
            if (t < (local >> 1))
            {
                uint i = 2u * t - (t & (j - 1u));
                sortShared(i, i + j, ((base + i) & k) == 0u);
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();
    for (uint e = t; e < local; e += SORT_THREADS)
    {
        if (n <= SORT_BLOCK)
        {
            if (base + e < alive)
                push.lists[current * push.budget + offset + base + e] = gSlots[e];
        }
        else
        {
            SortEntry entry;
            entry.key = gKeys[e];
            entry.slot = gSlots[e];
            push.sortEntries[push.sortJobs[sortJob].a.y + base + e] = entry;
        }
    }
}

[shader("compute")]
[numthreads(256, 1, 1)]
void particlesSortStep(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.threads)
        return;

    uint sortJob = findSortJob(id.x, true);
    uint job = push.sortJobs[sortJob].a.x;
    uint alive = push.ranges[push.jobs[job].range.x * R_STRIDE + R_ALIVE];
    uint n = sortSize(alive);
    uint pair = id.x - push.sortJobs[sortJob].b.x;
    if (push.sortK > n || pair >= (n >> 1))
        return;

    uint j = push.sortJ;
    uint i = 2u * pair - (pair & (j - 1u));
    uint first = push.sortJobs[sortJob].a.y + i;
    SortEntry a = push.sortEntries[first];
    SortEntry b = push.sortEntries[first + j];
    bool ascending = (i & push.sortK) == 0u;
    if (ascending ? a.key > b.key : a.key < b.key)
    {
        push.sortEntries[first] = b;
        push.sortEntries[first + j] = a;
    }
}

[shader("compute")]
[numthreads(512, 1, 1)]
void particlesSortMerge(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    uint t = thread.x;
    uint sortJob = findSortJob(group.x, false);
    uint job = push.sortJobs[sortJob].a.x;
    uint range = push.jobs[job].range.x * R_STRIDE;
    uint alive = push.ranges[range + R_ALIVE];
    uint n = sortSize(alive);
    uint base = (group.x - push.sortJobs[sortJob].a.w) * SORT_BLOCK;
    uint k = push.sortK;
    if (k > n || base >= n)
        return;

    uint entries = push.sortJobs[sortJob].a.y + base;
    for (uint e = t; e < SORT_BLOCK; e += SORT_THREADS)
    {
        SortEntry entry = push.sortEntries[entries + e];
        gKeys[e] = entry.key;
        gSlots[e] = entry.slot;
    }

    for (uint j = SORT_BLOCK >> 1; j > 0u; j >>= 1)
    {
        GroupMemoryBarrierWithGroupSync();
        if (t < (SORT_BLOCK >> 1))
        {
            uint i = 2u * t - (t & (j - 1u));
            sortShared(i, i + j, ((base + i) & k) == 0u);
        }
    }

    GroupMemoryBarrierWithGroupSync();
    uint offset = push.jobs[job].first.y;
    uint current = push.ranges[range + R_CURRENT];
    for (uint e = t; e < SORT_BLOCK; e += SORT_THREADS)
    {
        if (k == n)
        {
            // The last stage: the range is in order, and its list gets it.
            if (base + e < alive)
                push.lists[current * push.budget + offset + base + e] = gSlots[e];
        }
        else
        {
            SortEntry entry;
            entry.key = gKeys[e];
            entry.slot = gSlots[e];
            push.sortEntries[entries + e] = entry;
        }
    }
}
