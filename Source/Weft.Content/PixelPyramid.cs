using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Weft.Content;

/// <summary>
/// The levels of a texture in one block of native memory, level 0 first, each tightly packed RGBA8. An import builds one for each texture and gives the block back the moment the encoder is done with it, so that a 4K image
/// and its mip chain (64 MB and a third more) never become garbage the collector has to find: the memory in use at any time is what the importer's budget says. Not thread safe; one owner, who disposes it.
/// </summary>
internal sealed unsafe class PixelPyramid : IDisposable
{
    private byte* _block;
    private readonly long[] _offsets;

    /// <param name="width">The width of level 0, 1 or more.</param>
    /// <param name="height">The height of level 0, 1 or more.</param>
    /// <param name="levels">How many levels there are: 1 for no mip chain, or <see cref="FullChain"/>.</param>
    public PixelPyramid(int width, int height, int levels)
    {
        if (width < 1 || height < 1 || levels < 1 || levels > FullChain(width, height))
        {
            throw new ArgumentOutOfRangeException(nameof(levels), $"A {width}x{height} texture has 1 to {FullChain(width, height)} levels, not {levels}.");
        }

        Width = width;
        Height = height;
        LevelCount = levels;
        _offsets = new long[levels + 1];
        for (int level = 0; level < levels; level++)
        {
            _offsets[level + 1] = _offsets[level] + LevelBytes(width, height, level);
        }

        _block = (byte*)NativeMemory.Alloc(checked((nuint)_offsets[levels]));
    }

    public int Width { get; }

    public int Height { get; }

    public int LevelCount { get; }

    /// <summary>The bytes of all the levels.</summary>
    public long ByteLength => _offsets[LevelCount];

    /// <summary>The number of levels of a full mip chain: down to 1x1.</summary>
    public static int FullChain(int width, int height) => 32 - int.LeadingZeroCount(Math.Max(width, height));

    /// <summary>The bytes of a level of a texture of <paramref name="width"/> x <paramref name="height"/>.</summary>
    public static long LevelBytes(int width, int height, int level) => (long)Math.Max(1, width >> level) * Math.Max(1, height >> level) * 4;

    /// <summary>The bytes of the first <paramref name="levels"/> levels of such a texture.</summary>
    public static long SizeOf(int width, int height, int levels)
    {
        long total = 0;
        for (int level = 0; level < levels; level++)
        {
            total += LevelBytes(width, height, level);
        }

        return total;
    }

    public Span<byte> Level(int level) => new(_block + _offsets[level], checked((int)(_offsets[level + 1] - _offsets[level])));

    public byte* LevelPointer(int level) => _block + _offsets[level];

    /// <summary>Copies the levels to arrays: the form a <see cref="TextureData"/> has.</summary>
    public IReadOnlyList<byte[]> ToArrays()
    {
        var arrays = new byte[LevelCount][];
        for (int level = 0; level < arrays.Length; level++)
        {
            arrays[level] = Level(level).ToArray();
        }

        return arrays;
    }

    /// <summary>A pyramid with a copy of <paramref name="levels"/> (the sizes of a mip chain of <paramref name="width"/> x <paramref name="height"/>).</summary>
    public static PixelPyramid From(IReadOnlyList<byte[]> levels, int width, int height)
    {
        var pyramid = new PixelPyramid(width, height, levels.Count);
        for (int level = 0; level < levels.Count; level++)
        {
            levels[level].CopyTo(pyramid.Level(level));
        }

        return pyramid;
    }

    public void Dispose()
    {
        if (_block != null)
        {
            NativeMemory.Free(_block);
            _block = null;
        }
    }
}
