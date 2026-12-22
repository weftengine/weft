using System;
using Weft.Native.Vulkan;
using Weft.Platform;

namespace Weft.Graphics.Vulkan;

public sealed unsafe partial class VulkanDevice
{
    public override GpuBuffer CreateBuffer(ulong size, BufferUsage usage, MemoryKind kind = MemoryKind.DeviceLocal, string? name = null) =>
        new VulkanBuffer(this, size, usage, kind, name);

    public override AccelerationStructure CreateBlas(in TriangleGeometry geometry, string? name = null)
    {
        RequireRayQuery();
        ulong triangles = geometry.IndexCount / 3;
        VkAccelerationStructureGeometryKHR vulkanGeometry = default;
        FillTriangles(ref vulkanGeometry, geometry);
        (ulong structure, ulong scratch) = BuildSizes(VkAccelerationStructureTypeKHR.BottomLevel, &vulkanGeometry, (uint)triangles);
        return new VulkanAccelerationStructure(this, AccelerationStructureKind.BottomLevel, structure, scratch, name);
    }

    public override AccelerationStructure CreateTlas(uint instanceCapacity, string? name = null)
    {
        RequireRayQuery();
        VkAccelerationStructureGeometryKHR vulkanGeometry = default;
        FillInstances(ref vulkanGeometry, 0);
        (ulong structure, ulong scratch) = BuildSizes(VkAccelerationStructureTypeKHR.TopLevel, &vulkanGeometry, instanceCapacity);
        return new VulkanAccelerationStructure(this, AccelerationStructureKind.TopLevel, structure, scratch, name);
    }

    private void RequireRayQuery()
    {
        if (!SupportsRayQuery)
        {
            throw NoRayQuery();
        }
    }

    /// <summary>The Vulkan description of triangles read from the engine's vertex layout: a float3 position first, 32-bit indices.</summary>
    internal static void FillTriangles(ref VkAccelerationStructureGeometryKHR geometry, in TriangleGeometry triangles)
    {
        geometry = new VkAccelerationStructureGeometryKHR
        {
            GeometryType = VkGeometryTypeKHR.Triangles,
            Flags = triangles.Opaque ? VkGeometryFlagBitsKHR.Opaque : 0,
        };
        geometry.Geometry.Triangles = new VkAccelerationStructureGeometryTrianglesDataKHR
        {
            VertexFormat = VkFormat.R32G32B32Sfloat,
            VertexData = new VkDeviceOrHostAddressConstKHR { DeviceAddress = triangles.VertexAddress },
            VertexStride = triangles.VertexStride,
            MaxVertex = triangles.VertexCount == 0 ? 0 : triangles.VertexCount - 1,
            IndexType = VkIndexType.Uint32,
            IndexData = new VkDeviceOrHostAddressConstKHR { DeviceAddress = triangles.IndexAddress },
        };
    }

    internal static void FillInstances(ref VkAccelerationStructureGeometryKHR geometry, ulong instancesAddress)
    {
        geometry = new VkAccelerationStructureGeometryKHR { GeometryType = VkGeometryTypeKHR.Instances };
        geometry.Geometry.Instances = new VkAccelerationStructureGeometryInstancesDataKHR
        {
            ArrayOfPointers = 0,
            Data = new VkDeviceOrHostAddressConstKHR { DeviceAddress = instancesAddress },
        };
    }

    /// <summary>How much memory a structure of up to <paramref name="primitives"/> triangles or instances takes, and how much scratch building it needs.</summary>
    private (ulong Structure, ulong Scratch) BuildSizes(VkAccelerationStructureTypeKHR type, VkAccelerationStructureGeometryKHR* geometry, uint primitives)
    {
        var info = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            Type = type,
            Flags = BuildFlags(type),
            Mode = VkBuildAccelerationStructureModeKHR.Build,
            GeometryCount = 1,
            PGeometries = geometry,
        };
        var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
        Commands.GetAccelerationStructureBuildSizesKHR(Handle, VkAccelerationStructureBuildTypeKHR.Device, &info, &primitives, &sizes);

        // Both are kept to the alignment the build needs of its scratch, and the structure's size to the 256 its offset in a buffer needs.
        return (Align(sizes.AccelerationStructureSize, 256), Align(sizes.BuildScratchSize, AccelerationStructureScratchAlignment));
    }

    /// <summary>A bottom-level structure is built once and searched often; the top-level one is rebuilt every frame.</summary>
    internal static VkBuildAccelerationStructureFlagBitsKHR BuildFlags(VkAccelerationStructureTypeKHR type) =>
        type == VkAccelerationStructureTypeKHR.TopLevel ? VkBuildAccelerationStructureFlagBitsKHR.PreferFastBuild : VkBuildAccelerationStructureFlagBitsKHR.PreferFastTrace;

    private static ulong Align(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    public override GpuImage CreateImage(in ImageDescription description, string? name = null) => new VulkanImage(this, description, name);

    public override GpuSampler CreateSampler(in SamplerDescription description, string? name = null) => new VulkanSampler(this, description, name);

    /// <summary>A swapchain for the window the device was created for.</summary>
    public override Swapchain CreateSwapchain(bool vsync = true)
    {
        if (_window is null || _surface.Value == 0)
        {
            throw new InvalidOperationException("The device was created without a window, so it cannot present.");
        }

        Window window = _window;
        return new VulkanSwapchain(this, _surface, () => window.PixelSize, vsync);
    }

    public override FrameLoop CreateFrameLoop(Swapchain? swapchain = null, int framesInFlight = 2, int arenaBytes = 4 * 1024 * 1024) =>
        new VulkanFrameLoop(this, swapchain, framesInFlight, arenaBytes);

    internal VkSemaphore CreateBinarySemaphore()
    {
        var info = new VkSemaphoreCreateInfo();
        VkSemaphore semaphore;
        VulkanException.Check(Commands.CreateSemaphore(Handle, &info, null, &semaphore), "vkCreateSemaphore");
        return semaphore;
    }

    internal VkSemaphore CreateTimelineSemaphore(ulong initialValue = 0)
    {
        var type = new VkSemaphoreTypeCreateInfo { SemaphoreType = VkSemaphoreType.Timeline, InitialValue = initialValue };
        var info = new VkSemaphoreCreateInfo { PNext = &type };
        VkSemaphore semaphore;
        VulkanException.Check(Commands.CreateSemaphore(Handle, &info, null, &semaphore), "vkCreateSemaphore");
        return semaphore;
    }
}
