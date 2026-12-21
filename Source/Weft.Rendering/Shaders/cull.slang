// Culling of the frame's mesh instances against several views at once, and the lists the depth prepass, the forward pass and the shadow passes draw (Docs/engine/graphics/rendering.md, "The cull pass"). The
// dispatch is (instances / 64) x views: a thread tests one instance's box (camera-relative, in the record) against one view, and a survivor appends a DrawIndexedIndirectCommand to the command range of its
// (bucket, index block) with an atomic counter. A view is the main camera's frustum, a shadow cascade's orthographic box or a local light's sphere; every view has its own copy of the layout of the ranges
// (its commands start at view * totalCommands, its counters at view * rangeCount), and a range has room for every instance the CPU put in it, so nothing is ever dropped. The draw order inside a range is the order
// the threads got to the counter.
//
// The frustum's planes are the Frustum of Weft.Core (the normals are not unit length; the distance of the box's farthest corner along a normal is what is tested, in the order the CPU adds it, so the two agree to
// the bit unless the GPU fuses a multiply and an add), the cascade's and the sphere's tests are ShadowMath.IntersectsOrtho and ShadowMath.IntersectsSphere. A skinned instance is never culled by any view: its box
// is the mesh's at rest. Blended instances have no range, so no view lists them.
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
    uint pad0;
    uint pad1;
    uint pad2;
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

[shader("compute")] [numthreads(64, 1, 1)]
void cullInstances(uint3 id : SV_DispatchThreadID)
{
    CullData* data = push.data;
    uint index = id.x;
    uint viewIndex = id.y;
    if (index >= data->instanceCount || viewIndex >= data->viewCount)
        return;

    Instance* instance = push.frame->instances + index;
    uint range = instance->range;
    if (range == NO_RANGE)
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
    }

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
