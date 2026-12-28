using System;
using Weft.Native.Vulkan;
using Weft.Platform;

namespace Weft.Graphics.Vulkan;

public sealed unsafe partial class VulkanDevice
{
    public override GpuBuffer CreateBuffer(ulong size, BufferUsage usage, MemoryKind kind = MemoryKind.DeviceLocal, string? name = null) =>
        new VulkanBuffer(this, size, usage, kind, name);

    public override AccelerationStructure CreateBlas(in TriangleGeometry geometry, string? name = null, bool allowUpdate = false)
    {
        RequireRayQuery();
        ulong triangles = geometry.IndexCount / 3;
        VkAccelerationStructureGeometryKHR vulkanGeometry = default;
        FillTriangles(ref vulkanGeometry, geometry);
        (ulong structure, ulong scratch, ulong update) = BuildSizes(VkAccelerationStructureTypeKHR.BottomLevel, &vulkanGeometry, (uint)triangles, allowUpdate);
        return new VulkanAccelerationStructure(this, AccelerationStructureKind.BottomLevel, structure, scratch, update, allowUpdate, name);
    }

    public override AccelerationStructure CreateTlas(uint instanceCapacity, string? name = null)
    {
        RequireRayQuery();
        VkAccelerationStructureGeometryKHR vulkanGeometry = default;
        FillInstances(ref vulkanGeometry, 0);
        (ulong structure, ulong scratch, _) = BuildSizes(VkAccelerationStructureTypeKHR.TopLevel, &vulkanGeometry, instanceCapacity, false);
        return new VulkanAccelerationStructure(this, AccelerationStructureKind.TopLevel, structure, scratch, 0, false, name);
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

    /// <summary>How much memory a structure of up to <paramref name="primitives"/> triangles or instances takes, and how much scratch building it (and, when it allows updates, refitting it) needs.</summary>
    private (ulong Structure, ulong Scratch, ulong Update) BuildSizes(VkAccelerationStructureTypeKHR type, VkAccelerationStructureGeometryKHR* geometry, uint primitives, bool allowUpdate)
    {
        var info = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            Type = type,
            Flags = BuildFlags(type, allowUpdate),
            Mode = VkBuildAccelerationStructureModeKHR.Build,
            GeometryCount = 1,
            PGeometries = geometry,
        };
        var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
        Commands.GetAccelerationStructureBuildSizesKHR(Handle, VkAccelerationStructureBuildTypeKHR.Device, &info, &primitives, &sizes);

        // Both are kept to the alignment the build needs of its scratch, and the structure's size to the 256 its offset in a buffer needs.
        return (Align(sizes.AccelerationStructureSize, 256), Align(sizes.BuildScratchSize, AccelerationStructureScratchAlignment), allowUpdate ? Align(Math.Max(sizes.UpdateScratchSize, 1), AccelerationStructureScratchAlignment) : 0);
    }

    /// <summary>A bottom-level structure is built once and searched often; the top-level one is rebuilt every frame, and so is one that follows a skinned mesh (it is refitted, which asks for a fast build and the update flag).</summary>
    internal static VkBuildAccelerationStructureFlagBitsKHR BuildFlags(VkAccelerationStructureTypeKHR type, bool allowUpdate = false) =>
        allowUpdate ? VkBuildAccelerationStructureFlagBitsKHR.PreferFastBuild | VkBuildAccelerationStructureFlagBitsKHR.AllowUpdate
        : type == VkAccelerationStructureTypeKHR.TopLevel ? VkBuildAccelerationStructureFlagBitsKHR.PreferFastBuild : VkBuildAccelerationStructureFlagBitsKHR.PreferFastTrace;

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

    public override Swapchain CreateSwapchain(Window window, bool vsync = true)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (ReferenceEquals(window, _window))
        {
            return CreateSwapchain(vsync);
        }

        if (!SupportsSwapchain)
        {
            throw new InvalidOperationException("The device was created without a window, so it cannot present.");
        }

        VkSurfaceKHR surface = CreateSurface(Instance, window);
        try
        {
            uint present;
            VulkanException.Check(Instance.Commands.GetPhysicalDeviceSurfaceSupportKHR(Physical.Handle, QueueFamily, surface, &present), "vkGetPhysicalDeviceSurfaceSupportKHR");
            if (present == 0)
            {
                throw new VulkanException($"{Name} cannot present to the window '{window.Title}' with the queue the engine uses.");
            }

            return new VulkanSwapchain(this, surface, () => window.PixelSize, vsync, ownsSurface: true);
        }
        catch
        {
            DestroySurface(Instance, surface);
            throw;
        }
    }

    /// <summary>Frees a surface that <see cref="CreateSwapchain(Window, bool)"/> made, once its swapchain is gone.</summary>
    internal void DestroySurface(VkSurfaceKHR surface) => DestroySurface(Instance, surface);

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
