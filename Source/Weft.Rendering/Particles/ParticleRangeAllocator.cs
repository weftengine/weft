using System;
using System.Collections.Generic;

namespace Weft.Rendering;

/// <summary>
/// Hands out runs of slots of the particle pool: first fit over the free runs, which are kept sorted and merged with their neighbours when a run is given back, so that a pool that has every run back is one free run again
/// and cannot have lost slots to fragmentation. Used by the renderer's thread only. It does not touch the GPU: it is the CPU's record of which slots belong to which range.
/// </summary>
internal sealed class ParticleRangeAllocator
{
    private readonly List<(int Offset, int Size)> _free = [];

    /// <summary>Makes an allocator over <paramref name="size"/> slots, all free.</summary>
    public ParticleRangeAllocator(int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        Size = size;
        _free.Add((0, size));
    }

    /// <summary>The slots there are.</summary>
    public int Size { get; }

    /// <summary>The slots taken.</summary>
    public int Used { get; private set; }

    /// <summary>The number of separate free runs: 1 when nothing is fragmented (or taken, or given), 0 when every slot is taken.</summary>
    public int FreeRuns => _free.Count;

    /// <summary>The longest run of free slots, the most one allocation can get.</summary>
    public int LargestFree
    {
        get
        {
            int largest = 0;
            foreach ((_, int size) in _free)
            {
                largest = Math.Max(largest, size);
            }

            return largest;
        }
    }

    /// <summary>Takes <paramref name="size"/> slots from the first free run that holds them; false when none does.</summary>
    public bool TryAllocate(int size, out int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        for (int i = 0; i < _free.Count; i++)
        {
            (int start, int length) = _free[i];
            if (length < size)
            {
                continue;
            }

            if (length == size)
            {
                _free.RemoveAt(i);
            }
            else
            {
                _free[i] = (start + size, length - size);
            }

            Used += size;
            offset = start;
            return true;
        }

        offset = 0;
        return false;
    }

    /// <summary>Gives back a run that <see cref="TryAllocate"/> handed out (the same offset and size), and merges it with the free runs next to it.</summary>
    /// <exception cref="ArgumentException">The run is not inside the pool or overlaps a free run: it was not handed out.</exception>
    public void Free(int offset, int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        if (offset < 0 || offset > Size - size)
        {
            throw new ArgumentException($"The run {offset}+{size} is not inside the pool of {Size} slots.");
        }

        int index = 0;
        while (index < _free.Count && _free[index].Offset < offset)
        {
            index++;
        }

        bool touchesPrevious = index > 0 && _free[index - 1].Offset + _free[index - 1].Size == offset;
        bool touchesNext = index < _free.Count && offset + size == _free[index].Offset;
        if ((index > 0 && _free[index - 1].Offset + _free[index - 1].Size > offset) || (index < _free.Count && offset + size > _free[index].Offset))
        {
            throw new ArgumentException($"The run {offset}+{size} overlaps a free run: it was not handed out.");
        }

        Used -= size;
        if (touchesPrevious && touchesNext)
        {
            _free[index - 1] = (_free[index - 1].Offset, _free[index - 1].Size + size + _free[index].Size);
            _free.RemoveAt(index);
        }
        else if (touchesPrevious)
        {
            _free[index - 1] = (_free[index - 1].Offset, _free[index - 1].Size + size);
        }
        else if (touchesNext)
        {
            _free[index] = (offset, size + _free[index].Size);
        }
        else
        {
            _free.Insert(index, (offset, size));
        }
    }
}
