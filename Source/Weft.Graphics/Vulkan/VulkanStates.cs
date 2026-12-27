using Weft.Native.Vulkan;

namespace Weft.Graphics.Vulkan;

/// <summary>The table from a state to the stage, access and layout a barrier uses.</summary>
public static class VulkanStates
{
    public static (VkPipelineStageFlagBits2 Stages, VkAccessFlagBits2 Access, VkImageLayout Layout) Describe(ImageState state) => state switch
    {
        ImageState.Undefined => (VkPipelineStageFlagBits2.None, VkAccessFlagBits2.None, VkImageLayout.Undefined),
        ImageState.TransferSource => (VkPipelineStageFlagBits2.AllTransfer, VkAccessFlagBits2.TransferRead, VkImageLayout.TransferSrcOptimal),
        ImageState.TransferDestination => (VkPipelineStageFlagBits2.AllTransfer, VkAccessFlagBits2.TransferWrite, VkImageLayout.TransferDstOptimal),
        ImageState.ShaderRead => (
            VkPipelineStageFlagBits2.VertexShader | VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.ComputeShader, // the vertices of terrain read its heights, those of particles the shadow maps
            VkAccessFlagBits2.ShaderSampledRead,
            VkImageLayout.ShaderReadOnlyOptimal),
        ImageState.StorageReadWrite => (
            VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.ComputeShader,
            VkAccessFlagBits2.ShaderStorageRead | VkAccessFlagBits2.ShaderStorageWrite,
            VkImageLayout.General),
        ImageState.ColorAttachment => (
            VkPipelineStageFlagBits2.ColorAttachmentOutput,
            VkAccessFlagBits2.ColorAttachmentRead | VkAccessFlagBits2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal),
        ImageState.DepthAttachment => (
            VkPipelineStageFlagBits2.EarlyFragmentTests | VkPipelineStageFlagBits2.LateFragmentTests,
            VkAccessFlagBits2.DepthStencilAttachmentRead | VkAccessFlagBits2.DepthStencilAttachmentWrite,
            VkImageLayout.DepthAttachmentOptimal),
        ImageState.DepthRead => (
            VkPipelineStageFlagBits2.EarlyFragmentTests | VkPipelineStageFlagBits2.LateFragmentTests | VkPipelineStageFlagBits2.VertexShader | VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.ComputeShader,
            VkAccessFlagBits2.DepthStencilAttachmentRead | VkAccessFlagBits2.ShaderSampledRead,
            VkImageLayout.DepthReadOnlyOptimal),
        ImageState.Present => (VkPipelineStageFlagBits2.None, VkAccessFlagBits2.None, VkImageLayout.PresentSrcKhr),
        _ => throw new System.ArgumentOutOfRangeException(nameof(state)),
    };

    /// <summary>
    /// What a barrier out of <paramref name="state"/> waits for. Nothing is known of what was in an undefined resource, but its memory may have been written a moment ago (a transient takes over the image or the buffer of one
    /// the frame is done with): the barrier waits for every write there was.
    /// </summary>
    public static (VkPipelineStageFlagBits2 Stages, VkAccessFlagBits2 Access, VkImageLayout Layout) DescribeSource(ImageState state) => state == ImageState.Undefined
        ? (VkPipelineStageFlagBits2.AllCommands, VkAccessFlagBits2.MemoryWrite, VkImageLayout.Undefined)
        : Describe(state);

    /// <inheritdoc cref="DescribeSource(ImageState)"/>
    public static (VkPipelineStageFlagBits2 Stages, VkAccessFlagBits2 Access) DescribeSource(BufferState state) => state == BufferState.Undefined
        ? (VkPipelineStageFlagBits2.AllCommands, VkAccessFlagBits2.MemoryWrite)
        : Describe(state);

    public static (VkPipelineStageFlagBits2 Stages, VkAccessFlagBits2 Access) Describe(BufferState state) => state switch
    {
        BufferState.Undefined => (VkPipelineStageFlagBits2.None, VkAccessFlagBits2.None),
        BufferState.TransferSource => (VkPipelineStageFlagBits2.AllTransfer, VkAccessFlagBits2.TransferRead),
        BufferState.TransferDestination => (VkPipelineStageFlagBits2.AllTransfer, VkAccessFlagBits2.TransferWrite),
        BufferState.ShaderRead => (
            VkPipelineStageFlagBits2.VertexShader | VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.ComputeShader,
            VkAccessFlagBits2.ShaderRead | VkAccessFlagBits2.UniformRead),
        BufferState.ShaderWrite => (
            VkPipelineStageFlagBits2.VertexShader | VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.ComputeShader,
            VkAccessFlagBits2.ShaderRead | VkAccessFlagBits2.ShaderWrite),
        BufferState.VertexIndexRead => (VkPipelineStageFlagBits2.IndexInput | VkPipelineStageFlagBits2.VertexAttributeInput, VkAccessFlagBits2.IndexRead),
        BufferState.IndirectRead => (VkPipelineStageFlagBits2.DrawIndirect, VkAccessFlagBits2.IndirectCommandRead),
        BufferState.HostRead => (VkPipelineStageFlagBits2.Host, VkAccessFlagBits2.HostRead),
        BufferState.AccelerationStructureInput => (VkPipelineStageFlagBits2.AccelerationStructureBuildBitKhr, VkAccessFlagBits2.ShaderRead),
        BufferState.AccelerationStructureWrite => (
            VkPipelineStageFlagBits2.AccelerationStructureBuildBitKhr,
            VkAccessFlagBits2.AccelerationStructureReadBitKhr | VkAccessFlagBits2.AccelerationStructureWriteBitKhr),
        BufferState.AccelerationStructureRead => (
            VkPipelineStageFlagBits2.VertexShader | VkPipelineStageFlagBits2.FragmentShader | VkPipelineStageFlagBits2.ComputeShader | VkPipelineStageFlagBits2.AccelerationStructureBuildBitKhr,
            VkAccessFlagBits2.AccelerationStructureReadBitKhr),
        _ => throw new System.ArgumentOutOfRangeException(nameof(state)),
    };
}
