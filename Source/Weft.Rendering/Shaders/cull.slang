// Culling of the frame's mesh instances against several views at once, and the lists the depth prepass, the forward pass and the shadow passes draw (Docs/engine/graphics/rendering.md, "The cull pass"). The
// dispatch is (instances / 64) x views: a thread tests one instance's box (camera-relative, in the record) against one view, and a survivor appends a DrawIndexedIndirectCommand to the command range of its
// (bucket, index block) with an atomic counter. A view is the main camera's frustum, a shadow cascade's orthographic box or a local light's sphere; every view has its own copy of the layout of the ranges
// (its commands start at view * totalCommands, its counters at view * rangeCount), and a range has room for every instance the CPU put in it, so nothing is ever dropped. The draw order inside a range is the order
// the threads got to the counter.
//
// The frustum's planes are the Frustum of Weft.Core (the normals are not unit length; the distance of the box's farthest corner along a normal is what is tested, in the order the CPU adds it, so the two agree to
// the bit unless the GPU fuses a multiply and an add), the cascade's and the sphere's tests are ShadowMath.IntersectsOrtho and ShadowMath.IntersectsSphere. A skinned instance is never culled by any view: its box
// is the mesh's at rest. Blended instances have no range, so no view lists them.
//
// Occlusion (the camera's view only, Docs/engine/graphics/rendering.md, "Occlusion culling"): in the first phase (cullInstances) an instance that survives the frustum is also tested against the depth pyramid of the
// previous frame (hiz.slang), seen from the previous camera; one it hides is not listed but marked. After the depth prepass drew what the first phase kept and the pyramid was rebuilt from that depth, the second
// phase (cullOccluded) tests the marked instances again against the new pyramid, seen from this frame's camera, and lists the survivors in another view. So an instance the old pyramid wrongly hid is drawn after all:
// nothing a view can see is lost, whatever the old pyramid held.
//
// Levels of detail (Docs/engine/graphics/cluster-lod.md): an instance whose mesh has them (INSTANCE_CLUSTERED) is not listed by its instance's thread. The workgroups after the instances' (from
// CullData::instanceGroups on) each test a chunk of up to 64 clusters of one such instance: a thread keeps its cluster when the camera's choice takes it (its own error, seen from the camera, at most the
// threshold, its parent's over it: every view draws what the camera's choice is), tests the cluster's sphere against the view (and the pyramid) as an instance's box is, and lists a command of the cluster's
// triangles in the instance's range. The occlusion marks are by thread, so the second phase tests the hidden clusters again as it tests the instances.
#include "common.slang"

static const uint FRUSTUM_PLANES = 5;
static const uint VIEW_FRUSTUM = 0;
static const uint VIEW_ORTHO = 1;
static const uint VIEW_SPHERE = 2;

// A run of commands: where it starts in a view's commands, and how many instances were put in it.
struct CullRange
{
    uint firstCommand;
    uint capacity;
};

// A cluster of a mesh's levels of detail (GpuLodCluster mirrors it, 48 bytes): the spheres (in the mesh's space) its error and its parent's are measured from, its triangles in the mesh's indices (from the mesh's
// first one), and the errors (the parent's infinite where nothing replaces it).
struct LodCluster
{
    float4 bounds;
    float4 parentBounds;
    uint firstIndex;
    uint indexCountLevel;            // the indices in bits 0..23, its level of detail in bits 24..31
    float error;
    float parentError;
};

// Up to 64 clusters of one instance: one workgroup's (GpuClusterChunk mirrors it, 16 bytes).
struct ClusterChunk
{
    LodCluster* clusters;
    uint instance;
    uint count;
};

// One view to cull against (GpuCullView mirrors it, 96 bytes). `data` by kind:
//   VIEW_FRUSTUM: the five planes left, right, bottom, top, near (n.p + d >= 0 inside).
//   VIEW_ORTHO:   the columns of the rotation into the light's space (xyz), then (left, right, bottom, top) and (zMin, zMax) of the cascade's box in that space.
//   VIEW_SPHERE:  xyz the center, w the radius.
struct CullView
{
    uint kind;
    uint pad0;
    uint pad1;
    uint pad2;
    float4 data[FRUSTUM_PLANES];
};

// GpuCullData mirrors it. 224 bytes.
struct CullData
{
    CullView* views;
    CullRange* ranges;               // by Instance::range
    uint* commands;                  // five uints each: DrawIndexedIndirectCommand; view v's start at v * totalCommands
    uint* counters;                  // the commands written in each range of each view, at view * rangeCount + Instance::range (zeroed before the pass)
    uint instanceCount;
    uint viewCount;
    uint rangeCount;
    uint totalCommands;              // the commands of all the ranges: what one view takes
    uint cullEnabled;                // 0 keeps every instance (RenderSettings.CullDraws)
    uint occlusion;                  // 1: view 0 also tests against the pyramid (cullInstances); the second phase is cullOccluded
    uint targetView;                 // cullOccluded: the view its commands go to
    uint occludedCounter;            // cullOccluded: the index in the counters of the number of instances found hidden
    uint* marks;                     // an instance for each: 1 when the first phase found it hidden (zeroed by it)
    uint pyramid;                    // the pyramid's bindless index (every level), and how many
    uint pyramidMips;
    uint pyramidWidth;               // the first level's size, and the depth image's it was made from
    uint pyramidHeight;
    uint depthWidth;
    uint depthHeight;
    float4 params;                   // x: near, y: the relative margin of the depth test
    float4x4 viewProj;               // the unjittered view-projection the pyramid was seen with
    float4 cameraDelta;              // xyz: added to a camera-relative position to be relative to that camera
    ClusterChunk* chunks;            // the workgroups from instanceGroups on test one each
    uint instanceGroups;             // the workgroups of 64 that test the instances
    uint lodTriangleCounter;         // the index in the counters of the triangles the camera's views drew by clusters
    float4 lod;                      // x: the pixels a unit of error covers at a distance of 1, y: the nearest distance an error is seen from, w: the threshold in pixels (ClusterLodMath)
    float4 eye;                      // xyz: where the choice of the clusters is made from, relative to the camera: 0, or the place the culling was frozen at (RenderSettings.FreezeCulling)
};

struct CullPush
{
    FrameData* frame;
    CullData* data;
};
[[vk::push_constant]] ConstantBuffer<CullPush> push PUSH_SLOT;

bool insideFrustum(CullView* view, float3 center, float3 extents)
{
    for (uint p = 0; p < FRUSTUM_PLANES; p++)
    {
        float4 plane = view->data[p];
        float centerSide = ((plane.x * center.x) + (plane.y * center.y)) + (plane.z * center.z);
        float reach = ((abs(plane.x) * extents.x) + (abs(plane.y) * extents.y)) + (abs(plane.z) * extents.z);
        if ((centerSide + reach) + plane.w < 0.0)
            return false;
    }

    return true;
}

bool insideOrtho(CullView* view, float3 center, float3 extents)
{
    float3 columnX = view->data[0].xyz;
    float3 columnY = view->data[1].xyz;
    float3 columnZ = view->data[2].xyz;
    float3 lightCenter = float3(dot(center, columnX), dot(center, columnY), dot(center, columnZ));
    float3 lightExtents = float3(dot(abs(columnX), extents), dot(abs(columnY), extents), dot(abs(columnZ), extents));
    float4 sides = view->data[3];    // left, right, bottom, top
    float2 depths = view->data[4].xy; // zMin, zMax
    return (lightCenter.x + lightExtents.x) >= sides.x
        && (lightCenter.x - lightExtents.x) <= sides.y
        && (lightCenter.y + lightExtents.y) >= sides.z
        && (lightCenter.y - lightExtents.y) <= sides.w
        && (lightCenter.z + lightExtents.z) >= depths.x
        && (lightCenter.z - lightExtents.z) <= depths.y;
}

bool insideSphere(CullView* view, float3 center, float3 extents)
{
    float4 sphere = view->data[0];
    float3 delta = max(abs(sphere.xyz - center) - extents, float3(0.0));
    return dot(delta, delta) <= sphere.w * sphere.w;
}

bool insideView(CullView* view, float3 center, float3 extents)
{
    return view->kind == VIEW_FRUSTUM ? insideFrustum(view, center, extents)
         : view->kind == VIEW_ORTHO ? insideOrtho(view, center, extents)
         : insideSphere(view, center, extents);
}

// The largest scale of the matrix's axes (its rows): what a length of the mesh becomes at most (ClusterLodMath.Scale).
float axisScale(float4x4 world)
{
    return max(max(length(world[0].xyz), length(world[1].xyz)), length(world[2].xyz));
}

// How many pixels an error (in the mesh's units) covers, seen from `eye` (relative to the camera, as the world matrix is) at the nearest point of the sphere; 0 for none, infinite for an infinite one
// (ClusterLodMath.ProjectedError).
float projectedError(float4 sphere, float error, float4x4 world, float scale, float4 lod, float3 eye)
{
    if (error <= 0.0)
        return 0.0;
    if (isinf(error))
        return error;
    float3 center = mul(float4(sphere.xyz, 1.0), world).xyz;
    float distance = max(length(center - eye) - (sphere.w * scale), lod.y);
    return error * scale * lod.x / distance;
}

// The camera's choice: the cluster's error looks small enough and its parent's does not. The clusters of a group share their parent's sphere and error, so they all choose alike, and one level is drawn at each
// place of the mesh.
bool chosen(LodCluster* cluster, float4x4 world, float scale, float4 lod, float3 eye)
{
    return projectedError(cluster->bounds, cluster->error, world, scale, lod, eye) <= lod.w
        && projectedError(cluster->parentBounds, cluster->parentError, world, scale, lod, eye) > lod.w;
}

// Whether the box (camera-relative, as the record has it) is hidden by the pyramid: the nearest depth it can have is farther than the farthest depth the pyramid holds over the box's footprint (reverse-Z: the
// smallest). Mirrors OcclusionMath.IsOccluded, which says why each step is safe; false when in doubt.
bool hiddenByPyramid(CullData* data, float3 center, float3 extents)
{
    float2 uvMin = float2(3.0e38);
    float2 uvMax = float2(-3.0e38);
    float nearest = 0.0;
    for (uint corner = 0; corner < 8; corner++)
    {
        float3 sideOf = float3((corner & 1) != 0 ? 1.0 : -1.0, (corner & 2) != 0 ? 1.0 : -1.0, (corner & 4) != 0 ? 1.0 : -1.0);
        float3 position = center + (sideOf * extents) + data->cameraDelta.xyz;
        float4 clip = mul(float4(position, 1.0), data->viewProj);
        if (clip.w < data->params.x)
            return false;
        float2 uv = (clip.xy / clip.w) * 0.5 + 0.5;
        uvMin = min(uvMin, uv);
        uvMax = max(uvMax, uv);
        nearest = max(nearest, clip.z / clip.w);
    }

    float2 pad = 1.0 / float2(data->depthWidth, data->depthHeight);
    uvMin -= pad;
    uvMax += pad;
    if (uvMax.x < 0.0 || uvMax.y < 0.0 || uvMin.x > 1.0 || uvMin.y > 1.0)
        return false;

    uvMin = max(uvMin, float2(0.0));
    uvMax = min(uvMax, float2(1.0));
    float2 size = (uvMax - uvMin) * float2(data->pyramidWidth, data->pyramidHeight);
    uint level = min(uint(ceil(log2(max(max(size.x, size.y), 1.0)))), data->pyramidMips - 1);
    uint levelWidth = max(data->pyramidWidth >> level, 1u);
    uint levelHeight = max(data->pyramidHeight >> level, 1u);
    int2 first = int2(min(uint(floor(uvMin.x * levelWidth)), levelWidth - 1), min(uint(floor(uvMin.y * levelHeight)), levelHeight - 1));
    int2 last = int2(min(uint(floor(uvMax.x * levelWidth)), levelWidth - 1), min(uint(floor(uvMax.y * levelHeight)), levelHeight - 1));
    float farthest = 3.0e38;
    for (int y = first.y; y <= last.y; y++)
    {
        for (int x = first.x; x <= last.x; x++)
            farthest = min(farthest, gTextures[data->pyramid].Load(int3(x, y, int(level))).x);
    }

    return nearest * (1.0 + data->params.y) < farthest;
}

// Appends a draw of instance `index` (indexCount indices from firstIndex) to its range in a view's commands.
// The `level` of detail goes with it for the debug views, in the field that is added to the indices' values: the shaders take it off again (SV_VertexID is the index's own value), except Metal's.
void appendCommand(CullData* data, uint range, uint viewIndex, uint indexCount, uint firstIndex, uint index, uint level)
{
    uint slot;
    InterlockedAdd(data->counters[(viewIndex * data->rangeCount) + range], 1u, slot);
    CullRange commandRange = data->ranges[range];
    if (slot >= commandRange.capacity)
        return;

    uint* command = data->commands + (((viewIndex * data->totalCommands) + commandRange.firstCommand + slot) * 5);
    command[0] = indexCount;
    command[1] = 1;
    command[2] = firstIndex;
#ifndef WEFT_METAL
    command[3] = level;
#else
    command[3] = 0;
#endif
    command[4] = index;
}

// Appends the draw of an instance to its range in a view's commands.
void listInstance(CullData* data, Instance* instance, uint index, uint viewIndex)
{
    appendCommand(data, instance->range, viewIndex, instance->indexCount, instance->firstIndex, index, 0u);
}

// Appends the draw of a cluster of instance `index` to the instance's range in a view's commands; a view of the camera's also counts its triangles.
void listCluster(CullData* data, Instance* instance, uint index, LodCluster* cluster, uint viewIndex, bool camera)
{
    uint indexCount = cluster->indexCountLevel & 0xFFFFFFu;
    appendCommand(data, instance->range, viewIndex, indexCount, instance->firstIndex + cluster->firstIndex, index, cluster->indexCountLevel >> 24);
    if (camera)
        InterlockedAdd(data->counters[data->lodTriangleCounter], indexCount / 3);
}

// Where a cluster is, as a box the views and the pyramid test: the cube around its sphere, camera-relative.
void clusterBox(LodCluster* cluster, float4x4 world, float scale, out float3 center, out float3 extents)
{
    center = mul(float4(cluster->bounds.xyz, 1.0), world).xyz;
    extents = float3(cluster->bounds.w * scale);
}

// The first phase for one cluster of a chunk against one view (`thread` is the thread's place in the marks).
void cullCluster(CullData* data, uint chunkIndex, uint lane, uint thread, uint viewIndex, bool testsOcclusion)
{
    ClusterChunk* chunk = data->chunks + chunkIndex;   // read through, not copied: a copy would keep its pointer in a variable, which older validators refuse
    if (lane >= chunk->count)
        return;

    if (testsOcclusion)
        data->marks[thread] = 0;

    Instance* instance = push.frame->instances + chunk->instance;
    LodCluster* cluster = chunk->clusters + lane;
    float scale = axisScale(instance->world);
    if (!chosen(cluster, instance->world, scale, data->lod, data->eye.xyz))
        return;

    if (data->cullEnabled != 0)
    {
        float3 center;
        float3 extents;
        clusterBox(cluster, instance->world, scale, center, extents);
        if (!insideView(data->views + viewIndex, center, extents))
            return;

        if (testsOcclusion && hiddenByPyramid(data, center, extents))
        {
            data->marks[thread] = 1;
            return;
        }
    }

    listCluster(data, instance, chunk->instance, cluster, viewIndex, viewIndex == 0);
}

// The second phase for one cluster of a chunk the first phase marked: listed in the camera's second view unless this frame's pyramid hides it too (the first phase chose it: the choice does not change).
void recullCluster(CullData* data, uint chunkIndex, uint lane, uint thread)
{
    ClusterChunk* chunk = data->chunks + chunkIndex;   // read through, not copied: a copy would keep its pointer in a variable, which older validators refuse
    if (lane >= chunk->count || data->marks[thread] == 0)
        return;

    Instance* instance = push.frame->instances + chunk->instance;
    LodCluster* cluster = chunk->clusters + lane;
    float3 center;
    float3 extents;
    clusterBox(cluster, instance->world, axisScale(instance->world), center, extents);
    if (!hiddenByPyramid(data, center, extents))
        listCluster(data, instance, chunk->instance, cluster, data->targetView, true);
}

[shader("compute")] [numthreads(64, 1, 1)]
void cullInstances(uint3 id : SV_DispatchThreadID, uint3 group : SV_GroupID, uint3 lane : SV_GroupThreadID)
{
    CullData* data = push.data;
    uint index = id.x;
    uint viewIndex = id.y;
    if (viewIndex >= data->viewCount)
        return;

    bool testsOcclusion = data->occlusion != 0 && viewIndex == 0;
    if (group.x >= data->instanceGroups)
    {
        cullCluster(data, group.x - data->instanceGroups, lane.x, index, viewIndex, testsOcclusion);
        return;
    }

    if (index >= data->instanceCount)
        return;

    if (testsOcclusion)
        data->marks[index] = 0;

    Instance* instance = push.frame->instances + index;
    if (instance->range == NO_RANGE || (instance->flags & INSTANCE_CLUSTERED) != 0)
        return;

    if (data->cullEnabled != 0 && (instance->flags & INSTANCE_SKINNED) == 0)
    {
        float3 center = instance->boxCenter.xyz;
        float3 extents = instance->boxExtents.xyz;
        if (!insideView(data->views + viewIndex, center, extents))
            return;

        if (testsOcclusion && hiddenByPyramid(data, center, extents))
        {
            data->marks[index] = 1;
            return;
        }
    }

    listInstance(data, instance, index, viewIndex);
}

// The second phase: the instances and the clusters the first one marked, against the pyramid of this frame's depth prepass.
[shader("compute")] [numthreads(64, 1, 1)]
void cullOccluded(uint3 id : SV_DispatchThreadID, uint3 group : SV_GroupID, uint3 lane : SV_GroupThreadID)
{
    CullData* data = push.data;
    uint index = id.x;
    if (group.x >= data->instanceGroups)
    {
        recullCluster(data, group.x - data->instanceGroups, lane.x, index);
        return;
    }

    if (index >= data->instanceCount || data->marks[index] == 0)
        return;

    Instance* instance = push.frame->instances + index;
    if (hiddenByPyramid(data, instance->boxCenter.xyz, instance->boxExtents.xyz))
    {
        InterlockedAdd(data->counters[data->occludedCounter], 1u);
        return;
    }

    listInstance(data, instance, index, data->targetView);
}
