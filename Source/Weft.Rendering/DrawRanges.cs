using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// How a frame's opaque and masked instances are laid out in the cull pass's commands: one <i>range</i> for every (bucket, index block, drawn by clusters or not) that has an instance, with room for exactly as many
/// commands as its instances can make (one each, or the most clusters that can be chosen of an instance drawn by clusters, so the cull pass cannot overflow it), one after the other. The CPU numbers the ranges as it meets the instances (<see cref="Add"/>), then <see cref="Layout"/>s them; the cull pass
/// finds an instance's range by the number in its record. The draw passes make one indirect draw per range.
/// </summary>
internal sealed class DrawRanges
{
    /// <summary>The commands never come in fewer than this many, and their buffer is rounded up to a power of two, so that the buffers of one frame slot are the same from frame to frame.</summary>
    private const int MinimumCommands = 64;

    private readonly List<Range> _ranges = [];
    private readonly Dictionary<(uint Bucket, GpuBuffer Indices, bool Clustered), int> _lookup = [];
    private int _lastIndex = -1;

    /// <summary>One range: what its instances have in common, and how many there are.</summary>
    internal struct Range
    {
        public uint Bucket;
        public GpuBuffer Indices;
        public uint Capacity;
        public uint FirstCommand;

        /// <summary>Its instances are drawn by clusters: its commands are clusters, which the statistics count apart.</summary>
        public bool Clustered;
    }

    /// <summary>How many ranges the frame has.</summary>
    public int Count => _ranges.Count;

    /// <summary>The instances in all the ranges that are drawn whole (one command each, which the GPU keeps or culls).</summary>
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

    /// <summary>
    /// Counts an instance of <paramref name="bucket"/> whose indices are in <paramref name="indices"/> (a block of the geometry pool) and returns the number of its range. An instance drawn by clusters gives the most
    /// that can be drawn of them at its distance as <paramref name="clusters"/> (0 for one drawn whole).
    /// </summary>
    public uint Add(uint bucket, GpuBuffer indices, uint clusters = 0)
    {
        // Instances of one model come in runs of the same bucket and block more often than not: the range of the previous one is tried first.
        bool clustered = clusters > 0;
        int index = _lastIndex;
        if (index < 0 || _ranges[index].Bucket != bucket || !ReferenceEquals(_ranges[index].Indices, indices) || _ranges[index].Clustered != clustered)
        {
            if (!_lookup.TryGetValue((bucket, indices, clustered), out index))
            {
                index = _ranges.Count;
                _ranges.Add(new Range { Bucket = bucket, Indices = indices, Clustered = clustered });
                _lookup.Add((bucket, indices, clustered), index);
            }

            _lastIndex = index;
        }

        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ranges)[index].Capacity += clustered ? clusters : 1;
        Instances += clustered ? 0 : 1;
        return (uint)index;
    }

    /// <summary>Whether each range's commands are clusters, in <paramref name="into"/> (made larger when it must; the frame slot keeps it).</summary>
    public bool[] ClusteredFlags(ref bool[]? into)
    {
        if (into is null || into.Length < _ranges.Count)
        {
            into = new bool[Math.Max(_ranges.Count, 16)];
        }

        for (int i = 0; i < _ranges.Count; i++)
        {
            into[i] = _ranges[i].Clustered;
        }

        return into;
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
    /// the camera's views and the cascades always get theirs.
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

    /// <summary>The counters after those of the ranges: the instances occlusion culling found hidden (<see cref="OccludedCounter"/>), and the triangles the camera's views drew by clusters (<see cref="LodTriangleCounter"/>).</summary>
    public const int ExtraCounters = 2;

    /// <summary>Where the counter of the instances occlusion culling found hidden is, after the counters of <paramref name="ranges"/> ranges in <paramref name="views"/> views.</summary>
    public static int OccludedCounter(int views, int ranges) => views * ranges;

    /// <summary>Where the counter of the triangles the camera's views drew by clusters is, after the counters of <paramref name="ranges"/> ranges in <paramref name="views"/> views.</summary>
    public static int LodTriangleCounter(int views, int ranges) => (views * ranges) + 1;

    /// <summary>The size of the counters' buffer for <paramref name="views"/> views, in bytes: a counter for every range of every view, and the <see cref="ExtraCounters"/> at the end.</summary>
    public ulong CounterBytes(int views) =>
        BitOperations.RoundUpToPowerOf2(Math.Max(16UL, ((ulong)views * (ulong)_ranges.Count) + ExtraCounters)) * sizeof(uint);
}
