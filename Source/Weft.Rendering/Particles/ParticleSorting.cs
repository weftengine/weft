using System;
using System.Collections.Generic;

namespace Weft.Rendering;

/// <summary>
/// The arithmetic of the particles' sort by depth (<c>particles_sort.slang</c>, Docs/engine/graphics/particles.md): a bitonic network over a range's alive particles made a power of two long, cut into blocks that one thread group
/// sorts in shared memory and the steps between blocks that go through the global buffer. The CPU knows only the ranges' capacities, so it strings the passes together for the largest; the GPU knows how many particles are alive,
/// and the threads of a range that has less to sort return at once.
/// </summary>
internal static class ParticleSorting
{
    /// <summary>The entries one thread group sorts in shared memory.</summary>
    public const int BlockSize = 1024;

    /// <summary>The threads of a block's group: each takes two entries.</summary>
    public const int BlockThreads = BlockSize / 2;

    /// <summary>The threads of a global step's group.</summary>
    public const int StepThreads = 256;

    /// <summary>The cells after which the curl noise's lattice repeats (<c>NOISE_PERIOD</c> in <c>particles_noise.slang</c>).</summary>
    public const int NoisePeriod = 256;

    /// <summary>The kinds of dispatch the sort makes.</summary>
    internal enum Kind
    {
        /// <summary>Each block sorted in shared memory, from the particles' distances.</summary>
        Local,

        /// <summary>One step of a stage, between entries at least a block apart, in the global buffer.</summary>
        Step,

        /// <summary>The rest of a stage, within each block, in shared memory.</summary>
        Merge,
    }

    /// <summary>The size a range of <paramref name="capacity"/> particles is sorted at: the next power of two, at least 2.</summary>
    public static int PaddedSize(int capacity)
    {
        int size = 2;
        while (size < capacity)
        {
            size <<= 1;
        }

        return size;
    }

    /// <summary>How many blocks of <see cref="BlockSize"/> entries a range sorted at <paramref name="paddedSize"/> has: at least one.</summary>
    public static int Blocks(int paddedSize) => Math.Max(1, paddedSize / BlockSize);

    /// <summary>
    /// The dispatches that sort ranges of at most <paramref name="largest"/> entries (a power of two): the blocks sorted first, then for each stage past the block's size its steps between blocks (the distance <c>J</c> halves from
    /// the half of the stage's size <c>K</c> down to a block) and the merge inside the blocks.
    /// </summary>
    public static IEnumerable<(Kind Kind, int K, int J)> Dispatches(int largest)
    {
        yield return (Kind.Local, 0, 0);
        for (int k = BlockSize * 2; k <= largest; k <<= 1)
        {
            for (int j = k >> 1; j >= BlockSize; j >>= 1)
            {
                yield return (Kind.Step, k, j);
            }

            yield return (Kind.Merge, k, 0);
        }
    }
}
