using System;
using System.Collections.Generic;

namespace Weft.Graphics;

/// <summary>
/// The upload memory of a frame slot: a block that is given out from its start. A frame that needs more goes on in another block, at least twice as large, and the slot's next frame starts in that one,
/// so a scene that grows costs a few allocations and not one a frame.
/// </summary>
internal sealed unsafe class FrameArena(GraphicsDevice device, int size, string name) : IDisposable
{
    private readonly List<GpuBuffer> _full = [];
    private GpuBuffer _block = Block(device, (ulong)size, name);
    private ulong _offset;

    public FrameAllocation Allocate(int size, int alignment)
    {
        ulong start = Align(_block, _offset, (ulong)alignment);
        if (start + (ulong)size > _block.Size)
        {
            GpuBuffer larger = Block(device, Math.Max(_block.Size * 2, (ulong)size + (ulong)alignment), name);
            _full.Add(_block);
            _block = larger;
            start = Align(_block, 0, (ulong)alignment);
        }

        _offset = start + (ulong)size;
        return new FrameAllocation(_block.Address + start, _block.Mapped + start, size);
    }

    /// <summary>Starts again from the front, when the GPU is done with everything that was given out.</summary>
    public void Reset()
    {
        DisposeFull();
        _offset = 0;
    }

    public void Dispose()
    {
        DisposeFull();
        _block.Dispose();
    }

    private void DisposeFull()
    {
        foreach (GpuBuffer block in _full)
        {
            block.Dispose();
        }

        _full.Clear();
    }

    private static ulong Align(GpuBuffer block, ulong offset, ulong alignment) => ((block.Address + offset + alignment - 1) & ~(alignment - 1)) - block.Address;

    private static GpuBuffer Block(GraphicsDevice device, ulong size, string name) => device.CreateBuffer(size, BufferUsage.Storage | BufferUsage.Uniform, MemoryKind.Upload, name);
}
