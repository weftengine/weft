using System;
using Weft.Core.Graphics;
using Weft.Interop;
using Weft.Native.Vulkan;

namespace Weft.Graphics.Vulkan;

/// <summary>A Vulkan command buffer being recorded.</summary>
public sealed unsafe class VulkanCommandRecorder : CommandRecorder
{
    private readonly VulkanDevice _device;

    internal VulkanCommandRecorder(VulkanDevice device, VkCommandBuffer handle)
        : base(device)
    {
        _device = device;
        Handle = handle;
    }

    public VkCommandBuffer Handle { get; }

    private VkDeviceCommands Commands => _device.Commands;

    public override void Barriers(ReadOnlySpan<ImageBarrier> images, ReadOnlySpan<BufferBarrier> buffers = default)
    {
        if (images.Length == 0 && buffers.Length == 0)
        {
            return;
        }

        var imageBarriers = new VkImageMemoryBarrier2[images.Length];
        for (int i = 0; i < images.Length; i++)
        {
            ImageBarrier b = images[i];
            var image = (VulkanImage)b.Image;
            (VkPipelineStageFlagBits2 srcStages, VkAccessFlagBits2 srcAccess, VkImageLayout oldLayout) = VulkanStates.DescribeSource(b.Before);
            (VkPipelineStageFlagBits2 dstStages, VkAccessFlagBits2 dstAccess, VkImageLayout newLayout) = VulkanStates.Describe(b.After);
            imageBarriers[i] = new VkImageMemoryBarrier2
            {
                SrcStageMask = srcStages,
                SrcAccessMask = srcAccess,
                DstStageMask = b.After == ImageState.Present ? VkPipelineStageFlagBits2.AllCommands : dstStages,
                DstAccessMask = dstAccess,
                OldLayout = oldLayout,
                NewLayout = newLayout,
                SrcQueueFamilyIndex = uint.MaxValue,
                DstQueueFamilyIndex = uint.MaxValue,
                Image = image.Handle,
                SubresourceRange = new VkImageSubresourceRange
                {
                    AspectMask = image.Aspect,
                    BaseMipLevel = b.BaseMip,
                    LevelCount = b.MipCount,
                    BaseArrayLayer = b.BaseLayer,
                    LayerCount = b.LayerCount,
                },
            };
        }

        var bufferBarriers = new VkBufferMemoryBarrier2[buffers.Length];
        for (int i = 0; i < buffers.Length; i++)
        {
            BufferBarrier b = buffers[i];
            (VkPipelineStageFlagBits2 srcStages, VkAccessFlagBits2 srcAccess) = VulkanStates.DescribeSource(b.Before);
            (VkPipelineStageFlagBits2 dstStages, VkAccessFlagBits2 dstAccess) = VulkanStates.Describe(b.After);
            bufferBarriers[i] = new VkBufferMemoryBarrier2
            {
                SrcStageMask = srcStages,
                SrcAccessMask = srcAccess,
                DstStageMask = dstStages,
                DstAccessMask = dstAccess,
                SrcQueueFamilyIndex = uint.MaxValue,
                DstQueueFamilyIndex = uint.MaxValue,
                Buffer = ((VulkanBuffer)b.Buffer).Handle,
                Offset = 0,
                Size = b.Buffer.Size,
            };
        }

        fixed (VkImageMemoryBarrier2* imageData = imageBarriers)
        fixed (VkBufferMemoryBarrier2* bufferData = bufferBarriers)
        {
            var dependency = new VkDependencyInfo
            {
                ImageMemoryBarrierCount = (uint)imageBarriers.Length,
                PImageMemoryBarriers = imageData,
                BufferMemoryBarrierCount = (uint)bufferBarriers.Length,
                PBufferMemoryBarriers = bufferData,
            };
            Commands.CmdPipelineBarrier2(Handle, &dependency);
        }
    }

    public override void BuildBlas(ReadOnlySpan<BlasBuild> builds)
    {
        if (builds.Length == 0)
        {
            return;
        }

        var geometries = new VkAccelerationStructureGeometryKHR[builds.Length];
        var infos = new VkAccelerationStructureBuildGeometryInfoKHR[builds.Length];
        var ranges = new VkAccelerationStructureBuildRangeInfoKHR[builds.Length];
        var rangePointers = new VkAccelerationStructureBuildRangeInfoKHR*[builds.Length];
        fixed (VkAccelerationStructureGeometryKHR* geometryData = geometries)
        fixed (VkAccelerationStructureBuildGeometryInfoKHR* infoData = infos)
        fixed (VkAccelerationStructureBuildRangeInfoKHR* rangeData = ranges)
        fixed (VkAccelerationStructureBuildRangeInfoKHR** rangePointerData = rangePointers)
        {
            for (int i = 0; i < builds.Length; i++)
            {
                BlasBuild build = builds[i];
                if (build.Structure.Kind != AccelerationStructureKind.BottomLevel)
                {
                    throw new ArgumentException("A bottom-level build was given a top-level structure.", nameof(builds));
                }

                var structure = (VulkanAccelerationStructure)build.Structure;
                if (build.Update && !structure.AllowUpdateFlag)
                {
                    throw new ArgumentException("A bottom-level structure that was not made with allowUpdate cannot be refitted.", nameof(builds));
                }

                VulkanDevice.FillTriangles(ref geometries[i], build.Geometry);
                infos[i] = new VkAccelerationStructureBuildGeometryInfoKHR
                {
                    Type = VkAccelerationStructureTypeKHR.BottomLevel,
                    Flags = VulkanDevice.BuildFlags(VkAccelerationStructureTypeKHR.BottomLevel, structure.AllowUpdateFlag),
                    Mode = build.Update ? VkBuildAccelerationStructureModeKHR.Update : VkBuildAccelerationStructureModeKHR.Build,
                    SrcAccelerationStructure = build.Update ? structure.Handle : default,
                    DstAccelerationStructure = structure.Handle,
                    GeometryCount = 1,
                    PGeometries = geometryData + i,
                    ScratchData = new VkDeviceOrHostAddressKHR { DeviceAddress = build.ScratchAddress },
                };
                ranges[i] = new VkAccelerationStructureBuildRangeInfoKHR { PrimitiveCount = build.Geometry.IndexCount / 3 };
                rangePointers[i] = rangeData + i;
            }

            Commands.CmdBuildAccelerationStructuresKHR(Handle, (uint)builds.Length, infoData, rangePointerData);
        }
    }

    public override void BuildTlas(AccelerationStructure tlas, ulong instancesAddress, uint instanceCount, ulong scratchAddress)
    {
        if (tlas.Kind != AccelerationStructureKind.TopLevel)
        {
            throw new ArgumentException("A top-level build was given a bottom-level structure.", nameof(tlas));
        }

        VkAccelerationStructureGeometryKHR geometry = default;
        VulkanDevice.FillInstances(ref geometry, instancesAddress);
        var info = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            Type = VkAccelerationStructureTypeKHR.TopLevel,
            Flags = VulkanDevice.BuildFlags(VkAccelerationStructureTypeKHR.TopLevel),
            Mode = VkBuildAccelerationStructureModeKHR.Build,
            DstAccelerationStructure = ((VulkanAccelerationStructure)tlas).Handle,
            GeometryCount = 1,
            PGeometries = &geometry,
            ScratchData = new VkDeviceOrHostAddressKHR { DeviceAddress = scratchAddress },
        };
        var range = new VkAccelerationStructureBuildRangeInfoKHR { PrimitiveCount = instanceCount };
        VkAccelerationStructureBuildRangeInfoKHR* rangePointer = &range;
        Commands.CmdBuildAccelerationStructuresKHR(Handle, 1, &info, &rangePointer);
    }

    public override void AccelerationStructureBarrier(bool afterShaders = false)
    {
        var barrier = new VkMemoryBarrier2
        {
            SrcStageMask = afterShaders
                ? VkPipelineStageFlagBits2.AccelerationStructureBuildBitKhr | VkPipelineStageFlagBits2.ComputeShader | VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.VertexShader
                : VkPipelineStageFlagBits2.AccelerationStructureBuildBitKhr,
            SrcAccessMask = VkAccessFlagBits2.AccelerationStructureWriteBitKhr,
            DstStageMask = VkPipelineStageFlagBits2.AccelerationStructureBuildBitKhr | VkPipelineStageFlagBits2.ComputeShader | VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.VertexShader,
            DstAccessMask = VkAccessFlagBits2.AccelerationStructureReadBitKhr | VkAccessFlagBits2.AccelerationStructureWriteBitKhr,
        };
        var dependency = new VkDependencyInfo { MemoryBarrierCount = 1, PMemoryBarriers = &barrier };
        Commands.CmdPipelineBarrier2(Handle, &dependency);
    }

    public override void CopyBuffer(GpuBuffer source, GpuBuffer destination, ulong size, ulong sourceOffset = 0, ulong destinationOffset = 0)
    {
        var region = new VkBufferCopy { SrcOffset = sourceOffset, DstOffset = destinationOffset, Size = size };
        Commands.CmdCopyBuffer(Handle, ((VulkanBuffer)source).Handle, ((VulkanBuffer)destination).Handle, 1, &region);
    }

    public override void CopyBufferToImage(GpuBuffer source, GpuImage destination, ReadOnlySpan<ImageRegion> regions)
    {
        VkBufferImageCopy[] copies = ToCopies(destination, regions);
        fixed (VkBufferImageCopy* data = copies)
        {
            Commands.CmdCopyBufferToImage(Handle, ((VulkanBuffer)source).Handle, ((VulkanImage)destination).Handle, VkImageLayout.TransferDstOptimal, (uint)copies.Length, data);
        }
    }

    public override void CopyImage(GpuImage source, GpuImage destination, ReadOnlySpan<ImageCopy> regions)
    {
        var copies = new VkImageCopy[regions.Length];
        VkImageAspectFlagBits aspect = VulkanConvert.SampledAspect(source.Format);
        for (int i = 0; i < regions.Length; i++)
        {
            ImageCopy r = regions[i];
            copies[i] = new VkImageCopy
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = r.SourceMip, BaseArrayLayer = r.SourceLayer, LayerCount = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = r.DestinationMip, BaseArrayLayer = r.DestinationLayer, LayerCount = 1 },
                Extent = new VkExtent3D { Width = r.Width, Height = r.Height, Depth = 1 },
            };
        }

        fixed (VkImageCopy* data = copies)
        {
            Commands.CmdCopyImage(Handle, ((VulkanImage)source).Handle, VkImageLayout.TransferSrcOptimal, ((VulkanImage)destination).Handle, VkImageLayout.TransferDstOptimal, (uint)copies.Length, data);
        }
    }

    public override void CopyImageToBuffer(GpuImage source, GpuBuffer destination, ReadOnlySpan<ImageRegion> regions)
    {
        VkBufferImageCopy[] copies = ToCopies(source, regions);
        fixed (VkBufferImageCopy* data = copies)
        {
            Commands.CmdCopyImageToBuffer(Handle, ((VulkanImage)source).Handle, VkImageLayout.TransferSrcOptimal, ((VulkanBuffer)destination).Handle, (uint)copies.Length, data);
        }
    }

    private static VkBufferImageCopy[] ToCopies(GpuImage image, ReadOnlySpan<ImageRegion> regions)
    {
        var copies = new VkBufferImageCopy[regions.Length];
        for (int i = 0; i < regions.Length; i++)
        {
            ImageRegion r = regions[i];
            copies[i] = new VkBufferImageCopy
            {
                BufferOffset = r.BufferOffset,
                ImageSubresource = new VkImageSubresourceLayers { AspectMask = VulkanConvert.SampledAspect(image.Format), MipLevel = r.MipLevel, BaseArrayLayer = r.ArrayLayer, LayerCount = 1 },
                ImageOffset = new VkOffset3D { X = r.OffsetX, Y = r.OffsetY, Z = 0 },
                ImageExtent = new VkExtent3D { Width = r.Width, Height = r.Height, Depth = r.Depth },
            };
        }

        return copies;
    }

    public override void FillBuffer(GpuBuffer buffer, uint value = 0, ulong offset = 0, ulong size = WholeSize)
    {
        if ((offset & 3) != 0 || (size != WholeSize && (size & 3) != 0))
        {
            throw new ArgumentException("The offset and size of a buffer fill are multiples of four.");
        }

        Commands.CmdFillBuffer(Handle, ((VulkanBuffer)buffer).Handle, offset, size, value);
    }

    public override void ClearImage(GpuImage image, System.Numerics.Vector4 color, uint baseMip = 0, uint mipCount = uint.MaxValue, uint baseLayer = 0, uint layerCount = uint.MaxValue)
    {
        var vulkan = (VulkanImage)image;
        var value = new VkClearColorValue();
        value.Float32[0] = color.X;
        value.Float32[1] = color.Y;
        value.Float32[2] = color.Z;
        value.Float32[3] = color.W;
        var range = new VkImageSubresourceRange { AspectMask = VkImageAspectFlagBits.Color, BaseMipLevel = baseMip, LevelCount = mipCount, BaseArrayLayer = baseLayer, LayerCount = layerCount };
        Commands.CmdClearColorImage(Handle, vulkan.Handle, VkImageLayout.TransferDstOptimal, &value, 1, &range);
    }

    public override void ClearDepthImage(GpuImage image, float depth = 0f, uint baseMip = 0, uint mipCount = uint.MaxValue, uint baseLayer = 0, uint layerCount = uint.MaxValue)
    {
        var vulkan = (VulkanImage)image;
        var value = new VkClearDepthStencilValue { Depth = depth, Stencil = 0 };
        var range = new VkImageSubresourceRange { AspectMask = vulkan.Aspect, BaseMipLevel = baseMip, LevelCount = mipCount, BaseArrayLayer = baseLayer, LayerCount = layerCount };
        Commands.CmdClearDepthStencilImage(Handle, vulkan.Handle, VkImageLayout.TransferDstOptimal, &value, 1, &range);
    }

    public override void BindPipeline(Pipeline pipeline)
    {
        var vulkan = (VulkanPipeline)pipeline;
        Commands.CmdBindPipeline(Handle, vulkan.BindPoint, vulkan.Handle);
        VkDescriptorSet set = _device.VulkanBindless.Set;
        Commands.CmdBindDescriptorSets(Handle, vulkan.BindPoint, _device.VulkanBindless.PipelineLayout, 0, 1, &set, 0, null);
        if (vulkan.BindPoint == VkPipelineBindPoint.Graphics)
        {
            SetFrontFace(vulkan.FrontFace); // dynamic state: the pipeline does not set it
        }
    }

    public override void SetFrontFace(FrontFace face) => Commands.CmdSetFrontFace(Handle, face.ToVulkan());

    protected override void PushBytes(ReadOnlySpan<byte> data)
    {
        fixed (byte* pointer = data)
        {
            Commands.CmdPushConstants(Handle, _device.VulkanBindless.PipelineLayout, VkShaderStageFlagBits.All, 0, (uint)data.Length, pointer);
        }
    }

    public override void Dispatch(uint groupsX, uint groupsY = 1, uint groupsZ = 1) => Commands.CmdDispatch(Handle, groupsX, groupsY, groupsZ);

    public override void DispatchIndirect(GpuBuffer arguments, ulong offset = 0) => Commands.CmdDispatchIndirect(Handle, ((VulkanBuffer)arguments).Handle, offset);

    public override void BeginRendering(uint width, uint height, ReadOnlySpan<ColorTarget> colors, DepthTarget? depth = null)
    {
        var colorInfos = stackalloc VkRenderingAttachmentInfo[Math.Max(1, colors.Length)];
        for (int i = 0; i < colors.Length; i++)
        {
            ColorTarget c = colors[i];
            colorInfos[i] = new VkRenderingAttachmentInfo
            {
                ImageView = ((VulkanImageView)c.View).Handle,
                ImageLayout = VkImageLayout.ColorAttachmentOptimal,
                LoadOp = c.Clear ? VkAttachmentLoadOp.Clear : VkAttachmentLoadOp.Load,
                StoreOp = c.Store ? VkAttachmentStoreOp.Store : VkAttachmentStoreOp.DontCare,
            };
            colorInfos[i].ClearValue.Color.Float32[0] = c.ClearColor.X;
            colorInfos[i].ClearValue.Color.Float32[1] = c.ClearColor.Y;
            colorInfos[i].ClearValue.Color.Float32[2] = c.ClearColor.Z;
            colorInfos[i].ClearValue.Color.Float32[3] = c.ClearColor.W;
        }

        VkRenderingAttachmentInfo depthInfo = default;
        if (depth is { } d)
        {
            depthInfo = new VkRenderingAttachmentInfo
            {
                ImageView = ((VulkanImageView)d.View).Handle,
                ImageLayout = d.ReadOnly ? VkImageLayout.DepthReadOnlyOptimal : VkImageLayout.DepthAttachmentOptimal,
                LoadOp = d.Clear ? VkAttachmentLoadOp.Clear : VkAttachmentLoadOp.Load,
                StoreOp = d.ReadOnly ? VkAttachmentStoreOp.None : d.Store ? VkAttachmentStoreOp.Store : VkAttachmentStoreOp.DontCare, // storing is a write, which a pass that only reads must not make
            };
            depthInfo.ClearValue.DepthStencil = new VkClearDepthStencilValue { Depth = d.ClearDepth };
        }

        var info = new VkRenderingInfo
        {
            RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = width, Height = height } },
            LayerCount = 1,
            ColorAttachmentCount = (uint)colors.Length,
            PColorAttachments = colorInfos,
            PDepthAttachment = depth is null ? null : &depthInfo,
        };
        Commands.CmdBeginRendering(Handle, &info);
        SetViewport(width, height);
    }

    public override void EndRendering() => Commands.CmdEndRendering(Handle);

    public override void SetViewport(int x, int y, uint width, uint height)
    {
        var viewport = new VkViewport { X = x, Y = y, Width = width, Height = height, MinDepth = 0f, MaxDepth = 1f };
        (uint sx, uint sy, uint sw, uint sh) = ClampScissor(x, y, width, height);
        var scissor = new VkRect2D { Offset = new VkOffset2D { X = (int)sx, Y = (int)sy }, Extent = new VkExtent2D { Width = sw, Height = sh } };
        Commands.CmdSetViewport(Handle, 0, 1, &viewport);
        Commands.CmdSetScissor(Handle, 0, 1, &scissor);
    }

    public override void SetScissor(int x, int y, uint width, uint height)
    {
        (uint sx, uint sy, uint sw, uint sh) = ClampScissor(x, y, width, height);
        var scissor = new VkRect2D { Offset = new VkOffset2D { X = (int)sx, Y = (int)sy }, Extent = new VkExtent2D { Width = sw, Height = sh } };
        Commands.CmdSetScissor(Handle, 0, 1, &scissor);
    }

    public override void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) =>
        Commands.CmdDraw(Handle, vertexCount, instanceCount, firstVertex, firstInstance);

    public override void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int vertexOffset = 0, uint firstInstance = 0) =>
        Commands.CmdDrawIndexed(Handle, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);

    public override void DrawIndexedIndirect(GpuBuffer commands, ulong offset, uint drawCount, uint stride = DrawIndexedIndirectCommand.Size)
    {
        VkBuffer buffer = ((VulkanBuffer)commands).Handle;
        if (drawCount <= 1 || _device.SupportsMultiDrawIndirect)
        {
            Commands.CmdDrawIndexedIndirect(Handle, buffer, offset, drawCount, stride);
            return;
        }

        // Without multiDrawIndirect a call may make one draw at most: one call each.
        for (uint i = 0; i < drawCount; i++)
        {
            Commands.CmdDrawIndexedIndirect(Handle, buffer, offset + (i * stride), 1, stride);
        }
    }

    public override void DrawIndexedIndirectCount(GpuBuffer commands, ulong offset, GpuBuffer count, ulong countOffset, uint maxDrawCount, uint stride = DrawIndexedIndirectCommand.Size)
    {
        if (!_device.SupportsDrawIndirectCount)
        {
            throw new NotSupportedException("This GPU has no drawIndirectCount: check GraphicsDevice.SupportsDrawIndirectCount, or use DrawIndexedIndirect with a maximum count.");
        }

        Commands.CmdDrawIndexedIndirectCount(Handle, ((VulkanBuffer)commands).Handle, offset, ((VulkanBuffer)count).Handle, countOffset, maxDrawCount, stride);
    }

    public override void BindIndexBuffer(GpuBuffer buffer, IndexFormat format = IndexFormat.Index32, ulong offset = 0) =>
        Commands.CmdBindIndexBuffer(Handle, ((VulkanBuffer)buffer).Handle, offset, format.ToVulkan());

    protected override void BeginLabel(string name, float r, float g, float b)
    {
        if (_device.Instance.HasDebugUtils)
        {
            fixed (byte* text = Utf8.ToZeroTerminated(name))
            {
                var label = new VkDebugUtilsLabelEXT { PLabelName = text };
                label.Color[0] = r;
                label.Color[1] = g;
                label.Color[2] = b;
                label.Color[3] = 1f;
                Commands.CmdBeginDebugUtilsLabelEXT(Handle, &label);
            }
        }
    }

    internal override void EndLabel()
    {
        if (_device.Instance.HasDebugUtils)
        {
            Commands.CmdEndDebugUtilsLabelEXT(Handle);
        }
    }
}
