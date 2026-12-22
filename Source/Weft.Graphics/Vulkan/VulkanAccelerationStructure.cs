using Weft.Native.Vulkan;

namespace Weft.Graphics.Vulkan;

/// <summary>A Vulkan acceleration structure and the buffer that holds it.</summary>
public sealed unsafe class VulkanAccelerationStructure : AccelerationStructure
{
    private readonly VulkanDevice _device;
    private readonly VulkanBuffer _storage;

    internal VulkanAccelerationStructure(VulkanDevice device, AccelerationStructureKind kind, ulong sizeBytes, ulong buildScratchBytes, string? name)
        : base(device, kind, sizeBytes, buildScratchBytes)
    {
        _device = device;
        _storage = new VulkanBuffer(device, sizeBytes, BufferUsage.AccelerationStructureStorage, MemoryKind.DeviceLocal, name is null ? null : name + " storage");
        try
        {
            var info = new VkAccelerationStructureCreateInfoKHR
            {
                Buffer = _storage.Handle,
                Offset = 0,
                Size = sizeBytes,
                Type = kind == AccelerationStructureKind.TopLevel ? VkAccelerationStructureTypeKHR.TopLevel : VkAccelerationStructureTypeKHR.BottomLevel,
            };
            VkAccelerationStructureKHR handle;
            VulkanException.Check(device.Commands.CreateAccelerationStructureKHR(device.Handle, &info, null, &handle), "vkCreateAccelerationStructureKHR");
            Handle = handle;
            if (name is not null)
            {
                device.SetDebugName(VkObjectType.AccelerationStructureKhr, handle.Value, name);
            }

            var addressInfo = new VkAccelerationStructureDeviceAddressInfoKHR { AccelerationStructure = handle };
            Address = device.Commands.GetAccelerationStructureDeviceAddressKHR(device.Handle, &addressInfo);
        }
        catch
        {
            _storage.Dispose();
            throw;
        }
    }

    public VkAccelerationStructureKHR Handle { get; }

    /// <inheritdoc/>
    public override ulong Address { get; }

    /// <inheritdoc/>
    public override GpuBuffer Storage => _storage;

    protected override void Release()
    {
        _device.Commands.DestroyAccelerationStructureKHR(_device.Handle, Handle, null);
        _storage.Dispose();
    }
}
