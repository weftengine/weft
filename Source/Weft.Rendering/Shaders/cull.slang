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

// GpuCullData mirrors it. 64 bytes.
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

// Appends the draw of an instance to its range in a view's commands.
void listInstance(CullData* data, Instance* instance, uint index, uint viewIndex)
{
    uint range = instance->range;
    uint slot;
    InterlockedAdd(data->counters[(viewIndex * data->rangeCount) + range], 1u, slot);
    CullRange commandRange = data->ranges[range];
    if (slot >= commandRange.capacity)
        return;

    uint* command = data->commands + (((viewIndex * data->totalCommands) + commandRange.firstCommand + slot) * 5);
    command[0] = instance->indexCount;
    command[1] = 1;
    command[2] = instance->firstIndex;
    command[3] = 0;
    command[4] = index;
}

[shader("compute")] [numthreads(64, 1, 1)]
void cullInstances(uint3 id : SV_DispatchThreadID)
{
    CullData* data = push.data;
    uint index = id.x;
    uint viewIndex = id.y;
    if (index >= data->instanceCount || viewIndex >= data->viewCount)
        return;

    bool testsOcclusion = data->occlusion != 0 && viewIndex == 0;
    if (testsOcclusion)
        data->marks[index] = 0;

    Instance* instance = push.frame->instances + index;
    if (instance->range == NO_RANGE)
        return;

    if (data->cullEnabled != 0 && (instance->flags & INSTANCE_SKINNED) == 0)
    {
        CullView* view = data->views + viewIndex;
        float3 center = instance->boxCenter.xyz;
        float3 extents = instance->boxExtents.xyz;
        bool inside = view->kind == VIEW_FRUSTUM ? insideFrustum(view, center, extents)
                    : view->kind == VIEW_ORTHO ? insideOrtho(view, center, extents)
                    : insideSphere(view, center, extents);
        if (!inside)
            return;

        if (testsOcclusion && hiddenByPyramid(data, center, extents))
        {
            data->marks[index] = 1;
            return;
        }
    }

    listInstance(data, instance, index, viewIndex);
}

// The second phase: the instances the first one marked, against the pyramid of this frame's depth prepass.
[shader("compute")] [numthreads(64, 1, 1)]
void cullOccluded(uint3 id : SV_DispatchThreadID)
{
    CullData* data = push.data;
    uint index = id.x;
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
