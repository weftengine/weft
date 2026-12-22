using System;
using System.Collections.Generic;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// A first-fit suballocator over a run of <c>capacity</c> units (here: indices), with a free list kept sorted by position and merged on <see cref="Free"/>. It holds no memory: it only
/// says where a range starts. Not thread-safe (<see cref="GeometryPool"/> locks around it).
/// </summary>
internal sealed class RangeAllocator
{
    private readonly List<(uint First, uint Count)> _free = [];

    public RangeAllocator(uint capacity)
    {
        Capacity = capacity;
        FreeCount = capacity;
        if (capacity > 0)
        {
            _free.Add((0, capacity));
        }
    }

    /// <summary>How many units there are in all.</summary>
    public uint Capacity { get; }

    /// <summary>How many units are free (they may be scattered: see <see cref="LargestFree"/>).</summary>
    public uint FreeCount { get; private set; }

    /// <summary>The units in the biggest free run: the most <see cref="TryAllocate"/> can give.</summary>
    public uint LargestFree
    {
        get
        {
            uint largest = 0;
            foreach ((_, uint count) in _free)
            {
                largest = Math.Max(largest, count);
            }

            return largest;
        }
    }

    /// <summary>How many separate free runs there are (1 when nothing is allocated, or when everything freed has merged back).</summary>
    public int FreeRuns => _free.Count;

    /// <summary>Takes <paramref name="count"/> units from the first free run that holds them. False when no run is big enough.</summary>
    public bool TryAllocate(uint count, out uint first)
    {
        first = 0;
        if (count == 0)
        {
            return false;
        }

        for (int i = 0; i < _free.Count; i++)
        {
            (uint start, uint length) = _free[i];
            if (length < count)
            {
                continue;
            }

            first = start;
            if (length == count)
            {
                _free.RemoveAt(i);
            }
            else
            {
                _free[i] = (start + count, length - count);
            }

            FreeCount -= count;
            return true;
        }

        return false;
    }

    /// <summary>Gives a range back; it merges with the free runs on either side of it.</summary>
    /// <exception cref="ArgumentException">The range is empty, is not inside the allocator, or overlaps a free run (it was freed already).</exception>
    public void Free(uint first, uint count)
    {
        if (count == 0 || (ulong)first + count > Capacity)
        {
            throw new ArgumentException("The range is empty or outside the allocator.");
        }

        // The first free run that starts after the range.
        int at = 0;
        while (at < _free.Count && _free[at].First < first)
        {
            at++;
        }

        bool touchesPrevious = false;
        if (at > 0)
        {
            (uint previousFirst, uint previousCount) = _free[at - 1];
            if (previousFirst + previousCount > first)
            {
                throw new ArgumentException("The range overlaps a free one.");
            }

            touchesPrevious = previousFirst + previousCount == first;
        }

        bool touchesNext = false;
        if (at < _free.Count)
        {
            if (first + count > _free[at].First)
            {
                throw new ArgumentException("The range overlaps a free one.");
            }

            touchesNext = first + count == _free[at].First;
        }

        if (touchesPrevious && touchesNext)
        {
            _free[at - 1] = (_free[at - 1].First, _free[at - 1].Count + count + _free[at].Count);
            _free.RemoveAt(at);
        }
        else if (touchesPrevious)
        {
            _free[at - 1] = (_free[at - 1].First, _free[at - 1].Count + count);
        }
        else if (touchesNext)
        {
            _free[at] = (first, count + _free[at].Count);
        }
        else
        {
            _free.Insert(at, (first, count));
        }

        FreeCount += count;
    }
}

/// <summary>Where a model's indices are: <see cref="Count"/> of them from <see cref="First"/> in <see cref="Buffer"/> (a block of a <see cref="GeometryPool"/>). A draw's first index is relative to the buffer's start.</summary>
internal readonly record struct IndexRange(GpuBuffer Buffer, uint First, uint Count)
{
    /// <summary>True for the range of nothing (<c>default</c>).</summary>
    public bool IsEmpty => Buffer is null;
}

/// <summary>
/// The 32-bit indices of every model in a few big device buffers instead of one buffer per model, so that a pass binds an index buffer once and every draw of it is a first index and a count (what an
/// indirect draw needs as well). A model <see cref="Allocate"/>s its range when it is made and <see cref="Free"/>s it when it is disposed.
/// </summary>
/// <remarks>
/// The pool is a chain of blocks, each a buffer with a <see cref="RangeAllocator"/>: a range is taken from the first block that has room, and when none has, a new block is made (the size of the last
/// one doubled, from <c>firstBlockIndices</c> up to <c>maxBlockIndices</c>, or exactly what a bigger model needs). A block is never resized or replaced, which is the point: a command buffer that bound it
/// (a frame being recorded, or one in flight) stays valid whatever is loaded meanwhile, with no wait and no copy. The cost is that a pass rebinds when the next draw's range is in another block; with the
/// default sizes a game of ordinary size has one block. A block that becomes entirely free is kept (freed ranges are reused, and a model may be loaded again at once); everything goes with the pool.
/// </remarks>
internal sealed class GeometryPool : IDisposable
{
    /// <summary>The indices in the first block (4 Mi: 16 MiB).</summary>
    public const uint DefaultFirstBlockIndices = 4u << 20;

    /// <summary>The most indices in a block that is made for the sake of growing (16 Mi: 64 MiB); a model that is bigger gets a block of its own, of exactly its size.</summary>
    public const uint DefaultMaxBlockIndices = 16u << 20;

    private readonly GraphicsDevice _device;
    private readonly uint _firstBlockIndices;
    private readonly uint _maxBlockIndices;
    private readonly List<Block> _blocks = [];
    private readonly object _lock = new();
    private bool _disposed;

    private sealed class Block(GpuBuffer buffer, uint capacity)
    {
        public GpuBuffer Buffer { get; } = buffer;

        public RangeAllocator Allocator { get; } = new(capacity);
    }

    public GeometryPool(GraphicsDevice device, uint firstBlockIndices = DefaultFirstBlockIndices, uint maxBlockIndices = DefaultMaxBlockIndices)
    {
        ArgumentOutOfRangeException.ThrowIfZero(firstBlockIndices);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBlockIndices, firstBlockIndices);
        _device = device;
        _firstBlockIndices = firstBlockIndices;
        _maxBlockIndices = maxBlockIndices;
    }

    /// <summary>How many buffers the pool has made.</summary>
    public int BlockCount
    {
        get
        {
            lock (_lock)
            {
                return _blocks.Count;
            }
        }
    }

    /// <summary>The indices that are allocated, in every block.</summary>
    public ulong UsedIndices
    {
        get
        {
            lock (_lock)
            {
                ulong used = 0;
                foreach (Block block in _blocks)
                {
                    used += block.Allocator.Capacity - block.Allocator.FreeCount;
                }

                return used;
            }
        }
    }

    /// <summary>The indices there is room for in every block, taken or not.</summary>
    public ulong CapacityIndices
    {
        get
        {
            lock (_lock)
            {
                ulong total = 0;
                foreach (Block block in _blocks)
                {
                    total += block.Allocator.Capacity;
                }

                return total;
            }
        }
    }

    /// <summary>Reserves room for <paramref name="count"/> indices, in the first block that has it, or in a new one. The room holds nothing yet: <see cref="Upload"/> fills it.</summary>
    public IndexRange Allocate(uint count)
    {
        ArgumentOutOfRangeException.ThrowIfZero(count);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (Block existing in _blocks)
            {
                if (existing.Allocator.TryAllocate(count, out uint at))
                {
                    return new IndexRange(existing.Buffer, at, count);
                }
            }

            uint grown = _blocks.Count == 0 ? _firstBlockIndices : (uint)Math.Min((ulong)_blocks[^1].Allocator.Capacity * 2, _maxBlockIndices);
            uint capacity = Math.Max(grown, count);
            GpuBuffer buffer = _device.CreateBuffer((ulong)capacity * sizeof(uint), BufferUsage.Index | BufferUsage.TransferDestination | (_device.SupportsRayQuery ? BufferUsage.AccelerationStructureInput : BufferUsage.None), MemoryKind.DeviceLocal, $"Geometry pool {_blocks.Count}");
            var block = new Block(buffer, capacity);
            _blocks.Add(block);
            if (!block.Allocator.TryAllocate(count, out uint first))
            {
                throw new InvalidOperationException("A new block is too small for what it was made for.");
            }

            return new IndexRange(buffer, first, count);
        }
    }

    /// <summary>Copies <paramref name="indices"/> into the start of <paramref name="range"/> and waits for it (loading, not per frame). Nothing that is drawing uses the range yet: it was just allocated.</summary>
    public void Upload(IndexRange range, ReadOnlySpan<uint> indices)
    {
        if (indices.Length > range.Count)
        {
            throw new ArgumentException("More indices than the range holds.", nameof(indices));
        }

        _device.UploadBuffer(range.Buffer, System.Runtime.InteropServices.MemoryMarshal.AsBytes(indices), (ulong)range.First * sizeof(uint), BufferState.VertexIndexRead);
    }

    /// <summary>
    /// Gives a range back. The caller has waited for the GPU to finish with it (a frame in flight may still read it: <see cref="GpuModel.Dispose"/> waits). After the pool is disposed this does nothing, so
    /// a model that outlives its renderer can still be disposed.
    /// </summary>
    public void Free(IndexRange range)
    {
        if (range.IsEmpty)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            foreach (Block block in _blocks)
            {
                if (ReferenceEquals(block.Buffer, range.Buffer))
                {
                    block.Allocator.Free(range.First, range.Count);
                    return;
                }
            }
        }

        throw new ArgumentException("The range is not from this pool.", nameof(range));
    }

    /// <summary>Frees the buffers. Ranges still allocated are gone with them: models that use them must not be drawn any more.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (Block block in _blocks)
            {
                block.Buffer.Dispose();
            }

            _blocks.Clear();
        }
    }
}

/// <summary>
/// A renderer's hold on its device's <see cref="GeometryPool"/>. The pool is one per device, shared by all its renderers (a model made by one can be drawn by another, as the editor's viewports and
/// thumbnails do), made by the first and destroyed with the last lease.
/// </summary>
internal sealed class GeometryPoolLease : IDisposable
{
    private static readonly Dictionary<GraphicsDevice, (GeometryPool Pool, int Leases)> s_pools = [];

    private readonly GraphicsDevice _device;
    private GeometryPool? _pool;

    private GeometryPoolLease(GraphicsDevice device, GeometryPool pool)
    {
        _device = device;
        _pool = pool;
    }

    /// <summary>The device's pool.</summary>
    public GeometryPool Pool => _pool ?? throw new ObjectDisposedException(nameof(GeometryPoolLease));

    /// <summary>Takes the device's pool, making it when no renderer has yet.</summary>
    public static GeometryPoolLease Acquire(GraphicsDevice device)
    {
        lock (s_pools)
        {
            (GeometryPool pool, int leases) = s_pools.TryGetValue(device, out var existing) ? existing : (new GeometryPool(device), 0);
            s_pools[device] = (pool, leases + 1);
            return new GeometryPoolLease(device, pool);
        }
    }

    public void Dispose()
    {
        lock (s_pools)
        {
            GeometryPool? pool = _pool;
            if (pool is null)
            {
                return;
            }

            _pool = null;
            (_, int leases) = s_pools[_device];
            if (leases > 1)
            {
                s_pools[_device] = (pool, leases - 1);
                return;
            }

            s_pools.Remove(_device);
            pool.Dispose();
        }
    }
}
