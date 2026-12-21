using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// How a frame's opaque and masked instances are laid out in the cull pass's commands: one <i>range</i> for every (bucket, index block) that has an instance, with room for exactly as many commands as it has
/// instances (so the cull pass cannot overflow it), one after the other. The CPU numbers the ranges as it meets the instances (<see cref="Add"/>), then <see cref="Layout"/>s them; the cull pass
/// finds an instance's range by the number in its record. The draw passes make one indirect draw per range.
/// </summary>
internal sealed class DrawRanges
{
    /// <summary>The commands never come in fewer than this many, and their buffer is rounded up to a power of two, so that the buffers of one frame slot are the same from frame to frame.</summary>
    private const int MinimumCommands = 64;

    private readonly List<Range> _ranges = [];
    private readonly Dictionary<(uint Bucket, GpuBuffer Indices), int> _lookup = [];
    private int _lastIndex = -1;

    /// <summary>One range: what its instances have in common, and how many there are.</summary>
    internal struct Range
    {
        public uint Bucket;
        public GpuBuffer Indices;
        public uint Capacity;
        public uint FirstCommand;
    }

    /// <summary>How many ranges the frame has.</summary>
    public int Count => _ranges.Count;

    /// <summary>The instances in all the ranges.</summary>
    public int Instances { get; private set; }

    /// <summary>The commands in all the ranges (valid after <see cref="Layout"/>).</summary>
    public uint TotalCommands { get; private set; }

    public ReadOnlySpan<Range> Ranges => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ranges);

    public void Clear()
    {
        _ranges.Clear();
        _lookup.Clear();
        _lastIndex = -1;
        Instances = 0;
        TotalCommands = 0;
    }

    /// <summary>Counts an instance of <paramref name="bucket"/> whose indices are in <paramref name="indices"/> (a block of the geometry pool) and returns the number of its range.</summary>
    public uint Add(uint bucket, GpuBuffer indices)
    {
        // Instances of one model come in runs of the same bucket and block more often than not: the range of the previous one is tried first.
        int index = _lastIndex;
        if (index < 0 || _ranges[index].Bucket != bucket || !ReferenceEquals(_ranges[index].Indices, indices))
        {
            if (!_lookup.TryGetValue((bucket, indices), out index))
            {
                index = _ranges.Count;
                _ranges.Add(new Range { Bucket = bucket, Indices = indices });
                _lookup.Add((bucket, indices), index);
            }

            _lastIndex = index;
        }

        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ranges)[index].Capacity++;
        Instances++;
        return (uint)index;
    }

    /// <summary>Puts the ranges one after the other, in the order they were met, and counts the commands.</summary>
    public void Layout()
    {
        Span<Range> ranges = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ranges);
        uint next = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            ranges[i].FirstCommand = next;
            next += ranges[i].Capacity;
        }

        TotalCommands = next;
    }

    /// <summary>
    /// The most commands, of all the views together, that local lights' views may take: 2 Mi, which is 40 MiB. A frame with many instances has few local lights' views then (<see cref="LocalViewBudget"/>);
    /// the camera and the cascades always get theirs.
    /// </summary>
    public const uint MaxCommands = 1u << 21;

    /// <summary>How many more views than the <paramref name="mandatory"/> ones (the camera's and the cascades') fit in <see cref="MaxCommands"/>, for the same ranges (0 when they do not even).</summary>
    public int LocalViewBudget(int mandatory)
    {
        uint perView = Math.Max(1u, TotalCommands);
        return Math.Max(0, (int)(MaxCommands / perView) - mandatory);
    }

    /// <summary>The size of the commands' buffer for <paramref name="views"/> views, in bytes: each view has the commands of every range (<see cref="TotalCommands"/>), and the whole is rounded up to a power of two.</summary>
    public ulong CommandBytes(int views) =>
        BitOperations.RoundUpToPowerOf2(Math.Max(MinimumCommands, (ulong)views * TotalCommands)) * DrawIndexedIndirectCommand.Size;

    /// <summary>The size of the counters' buffer for <paramref name="views"/> views, in bytes: a counter for every range of every view, and one more at the end (the instances occlusion culling found hidden).</summary>
    public ulong CounterBytes(int views) =>
        BitOperations.RoundUpToPowerOf2(Math.Max(16UL, ((ulong)views * (ulong)_ranges.Count) + 1)) * sizeof(uint);
}
