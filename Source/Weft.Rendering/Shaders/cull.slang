// Frustum culling of the frame's mesh instances, and the lists the depth prepass and the forward pass draw (Docs/engine/graphics/rendering.md, "The cull pass"). One thread per instance: it tests the
// instance's box (camera-relative, in the record) against the five planes of the main camera's unjittered view volume, and a survivor appends a DrawIndexedIndirectCommand to the command range of its
// (bucket, index block) with an atomic counter. A range has room for every instance the CPU put in it, so nothing is ever dropped. The draw order inside a range is the order the threads got to the counter.
//
// The planes are the Frustum of Weft.Core (the normals are not unit length; the distance of the box's farthest corner along a normal is what is tested, in the order the CPU adds it, so the two agree to
// the bit unless the GPU fuses a multiply and an add), written by the CPU into the CullData below. A skinned instance is never culled: its box is the mesh's at rest.
#include "common.slang"

static const uint FRUSTUM_PLANES = 5;

// A run of commands: where it starts in the commands, and how many instances were put in it.
struct CullRange
{
    uint firstCommand;
    uint capacity;
};

// GpuCullData mirrors it. 112 bytes, only 16-byte members.
struct CullData
{
    float4 planes[FRUSTUM_PLANES];   // left, right, bottom, top, near: n.p + d >= 0 inside
    CullRange* ranges;               // by Instance::range
    uint* commands;                  // five uints each: DrawIndexedIndirectCommand
    uint* counters;                  // by Instance::range: the commands written in the range (zeroed before the pass)
    uint instanceCount;
    uint cullEnabled;                // 0 keeps every instance (RenderSettings.CullDraws)
};

struct CullPush
{
    FrameData* frame;
    CullData* data;
};
[[vk::push_constant]] ConstantBuffer<CullPush> push PUSH_SLOT;

[shader("compute")] [numthreads(64, 1, 1)]
void cullInstances(uint3 id : SV_DispatchThreadID)
{
    CullData* data = push.data;
    uint index = id.x;
    if (index >= data->instanceCount)
        return;

    Instance* instance = push.frame->instances + index;
    uint range = instance->range;
    if (range == NO_RANGE)
        return;

    if (data->cullEnabled != 0 && (instance->flags & INSTANCE_SKINNED) == 0)
    {
        float3 center = instance->boxCenter.xyz;
        float3 extents = instance->boxExtents.xyz;
        for (uint p = 0; p < FRUSTUM_PLANES; p++)
        {
            float4 plane = data->planes[p];
            float centerSide = ((plane.x * center.x) + (plane.y * center.y)) + (plane.z * center.z);
            float reach = ((abs(plane.x) * extents.x) + (abs(plane.y) * extents.y)) + (abs(plane.z) * extents.z);
            if ((centerSide + reach) + plane.w < 0.0)
                return;
        }
    }

    uint slot;
    InterlockedAdd(data->counters[range], 1u, slot);
    CullRange commandRange = data->ranges[range];
    if (slot >= commandRange.capacity)
        return;

    uint* command = data->commands + ((commandRange.firstCommand + slot) * 5);
    command[0] = instance->indexCount;
    command[1] = 1;
    command[2] = instance->firstIndex;
    command[3] = 0;
    command[4] = index;
}
