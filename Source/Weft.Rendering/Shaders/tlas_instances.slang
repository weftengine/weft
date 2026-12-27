// Turns the frame's mesh instances into the instance records of the top-level acceleration structure (Docs/engine/graphics/ray-tracing.md): one thread per instance writes the 64 bytes
// VkAccelerationStructureInstanceKHR holds, and the build that follows makes the structure. Every instance is written, whether the cull pass keeps it or not (a ray leaves the screen), and
// one that has no bottom-level structure (its mesh is not built yet, or it is skinned) is written inactive: a zero address, which no ray hits.
#include "rt.slang"

// VkAccelerationStructureInstanceKHR: a 3x4 row-major transform, then the 24-bit custom index and 8-bit mask, the 24-bit shader binding table offset and 8-bit flags, and the address of the bottom-level structure.
struct TlasInstance
{
    float4 row0;
    float4 row1;
    float4 row2;
    uint customIndexAndMask;
    uint offsetAndFlags;
    uint blas0;
    uint blas1;
};

// VK_GEOMETRY_INSTANCE_* flags.
static const uint GEOMETRY_INSTANCE_CULL_DISABLE = 1;
static const uint GEOMETRY_INSTANCE_FLIP_FACING = 2;
static const uint GEOMETRY_INSTANCE_FORCE_OPAQUE = 4;
static const uint GEOMETRY_INSTANCE_FORCE_NO_OPAQUE = 8;

// Matches GpuTlasPush in GpuStructs.cs (32 bytes).
struct TlasPush
{
    Instance* instances;
    TlasInstance* output;
    uint count;
    uint pad0;
    uint pad1;
    uint pad2;
};

[[vk::push_constant]] ConstantBuffer<TlasPush> push PUSH_SLOT;

[shader("compute")]
[numthreads(64, 1, 1)]
void buildTlasInstances(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.count)
    {
        return;
    }

    float4x4 world = push.instances[id.x].world;
    uint flags = push.instances[id.x].flags;
    uint64_t blas = push.instances[id.x].blas;

    // The engine's matrices take row vectors (p * M, the translation in the fourth row); the structure's take column vectors, so its rows are the engine's columns.
    TlasInstance record;
    record.row0 = float4(world[0][0], world[1][0], world[2][0], world[3][0]);
    record.row1 = float4(world[0][1], world[1][1], world[2][1], world[3][1]);
    record.row2 = float4(world[0][2], world[1][2], world[2][2], world[3][2]);

    // No flag for a mirroring transform: a ray query decides which face is the front in the object's space, where the winding is the mesh's own, so the front of a mirrored instance is still the side its
    // normals face (the side a shader shading the hit expects).

    uint mask = RT_MASK_OPAQUE;
    uint instanceFlags = GEOMETRY_INSTANCE_CULL_DISABLE | GEOMETRY_INSTANCE_FORCE_OPAQUE;
    if ((flags & INSTANCE_MASK) != 0)
    {
        mask = RT_MASK_MASKED;
        instanceFlags = GEOMETRY_INSTANCE_CULL_DISABLE | GEOMETRY_INSTANCE_FORCE_NO_OPAQUE;
    }
    else if ((flags & INSTANCE_BLEND) != 0)
    {
        mask = RT_MASK_BLEND;
        instanceFlags = GEOMETRY_INSTANCE_CULL_DISABLE | GEOMETRY_INSTANCE_FORCE_NO_OPAQUE;
    }

    if ((flags & INSTANCE_NO_SHADOW) != 0)
    {
        mask = RT_MASK_NO_SHADOW;
    }

    if ((flags & INSTANCE_SKINNED) != 0)
    {
        mask |= RT_MASK_SKINNED;
    }

    // The skinned vertices are in the structure as the joints left them: when those mirror the mesh, its winding is turned over in the object's space too.
    if ((flags & INSTANCE_MIRRORED_SKIN) != 0)
    {
        instanceFlags |= GEOMETRY_INSTANCE_FLIP_FACING;
    }

    if (blas == 0)
    {
        mask = 0;
    }

    record.customIndexAndMask = (id.x & 0x00FFFFFFu) | (mask << 24);
    record.offsetAndFlags = instanceFlags << 24;
    record.blas0 = uint(blas & 0xFFFFFFFFu);
    record.blas1 = uint(blas >> 32);
    push.output[id.x] = record;
}
