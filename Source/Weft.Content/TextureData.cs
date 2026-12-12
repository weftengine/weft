using System;
using System.Collections.Generic;
using Weft.Core.Graphics;

namespace Weft.Content;

public enum TextureFilter
{
    Nearest,
    Linear,
}

public enum TextureWrap
{
    Repeat,
    MirroredRepeat,
    ClampToEdge,
}

/// <summary>How a texture is sampled: glTF's sampler, reduced to what the renderer has.</summary>
public readonly record struct SamplerData(TextureFilter Filter, bool Mipmaps, TextureWrap WrapU, TextureWrap WrapV)
{
    public static SamplerData Default { get; } = new(TextureFilter.Linear, true, TextureWrap.Repeat, TextureWrap.Repeat);
}

/// <summary>
/// A decoded texture ready to upload: the GPU format, the size, and the bytes of every mip level (largest first, each tightly packed). The levels are either an array each (<see cref="Mips"/>) or, for a texture
/// read from a cooked file, slices of one buffer (<see cref="IsPacked"/>): the buffer is uploaded as it is and each level is a region of it, with no copy per level.
/// </summary>
public sealed class TextureData
{
    private IReadOnlyList<byte[]>? _mips;
    private readonly ReadOnlyMemory<byte> _texels;
    private readonly long[]? _offsets;

    /// <summary>A texture whose levels are an array each.</summary>
    public TextureData(string name, PixelFormat format, int width, int height, IReadOnlyList<byte[]> mips, bool srgb, SamplerData sampler)
    {
        Name = name;
        Format = format;
        Width = width;
        Height = height;
        _mips = mips;
        LevelCount = mips.Count;
        Srgb = srgb;
        Sampler = sampler;
    }

    /// <summary>A texture whose levels are slices of one buffer, as a file that holds what the GPU samples has them (see <see cref="IsPacked"/>).</summary>
    /// <param name="name">What the texture is called.</param>
    /// <param name="format">The GPU format of the levels.</param>
    /// <param name="width">The width of level 0 in texels.</param>
    /// <param name="height">The height of level 0 in texels.</param>
    /// <param name="texels">The buffer; it must not change while the texture is used.</param>
    /// <param name="levelOffsets">Where each level starts in <paramref name="texels"/>, level 0 first; each is a multiple of the bytes of a block of the format (and so of 4), and the level ends inside the buffer.</param>
    /// <param name="srgb">Whether the colors are sRGB.</param>
    /// <param name="sampler">How the texture is sampled.</param>
    /// <exception cref="ArgumentException">The size is not at least 1x1, there are no levels or more than the size has, or one does not lie inside the buffer or is not aligned.</exception>
    public TextureData(string name, PixelFormat format, int width, int height, ReadOnlyMemory<byte> texels, IReadOnlyList<long> levelOffsets, bool srgb, SamplerData sampler)
    {
        ArgumentNullException.ThrowIfNull(levelOffsets);
        if (width < 1 || height < 1)
        {
            throw new ArgumentException($"A texture is at least 1x1 texels, not {width}x{height}.", nameof(width));
        }

        int chain = 32 - int.LeadingZeroCount(Math.Max(width, height)); // the levels from the full size down to one texel
        if (levelOffsets.Count < 1 || levelOffsets.Count > Math.Min(16, chain))
        {
            throw new ArgumentException($"A {width}x{height} texture has 1 to {Math.Min(16, chain)} levels, not {levelOffsets.Count}.", nameof(levelOffsets));
        }

        int block = FormatInfo.Block(format).BytesPerBlock;
        for (int level = 0; level < levelOffsets.Count; level++)
        {
            ulong size = FormatInfo.LevelSize(format, (uint)Math.Max(1, width >> level), (uint)Math.Max(1, height >> level));
            long offset = levelOffsets[level];
            if (offset < 0 || offset > texels.Length || offset % block != 0 || offset % 4 != 0 || size > (ulong)(texels.Length - offset))
            {
                throw new ArgumentException($"Level {level} does not lie inside the buffer, or does not start at a multiple of {Math.Max(4, block)} bytes.", nameof(levelOffsets));
            }
        }

        Name = name;
        Format = format;
        Width = width;
        Height = height;
        _texels = texels;
        _offsets = [.. levelOffsets];
        LevelCount = levelOffsets.Count;
        Srgb = srgb;
        Sampler = sampler;
    }

    public string Name { get; }

    public PixelFormat Format { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The number of mip levels.</summary>
    public int LevelCount { get; }

    /// <summary>
    /// The bytes of each mip level; level 0 is Width x Height. For a packed texture they are copies, made when this is first read: what uploads the texture reads <see cref="Texels"/> and
    /// <see cref="LevelOffsets"/> instead.
    /// </summary>
    public IReadOnlyList<byte[]> Mips => _mips ??= BuildMips();

    /// <summary>Whether the levels are slices of one buffer (<see cref="Texels"/>) and not an array each.</summary>
    public bool IsPacked => _offsets is not null;

    /// <summary>The buffer the levels of a packed texture are in (empty when it is not packed). It may hold more than the levels (the file they came from), so that nothing is copied.</summary>
    public ReadOnlyMemory<byte> Texels => _texels;

    /// <summary>Where each level starts in <see cref="Texels"/> (empty when the texture is not packed).</summary>
    public IReadOnlyList<long> LevelOffsets => _offsets ?? [];

    /// <summary>The colors are sRGB encoded (the format is an sRGB one and the GPU decodes on sampling).</summary>
    public bool Srgb { get; }

    public SamplerData Sampler { get; }

    /// <summary>The texture group used for quality scaling (UI textures never drop top mip levels).</summary>
    public Textures.WtexGroup Group { get; init; } = Textures.WtexGroup.World;

    /// <summary>Per-texture mip bias from import settings.</summary>
    public sbyte LodBias { get; init; }

    private byte[][] BuildMips()
    {
        byte[][] mips = new byte[LevelCount][];
        for (int level = 0; level < mips.Length; level++)
        {
            int size = checked((int)FormatInfo.LevelSize(Format, (uint)Math.Max(1, Width >> level), (uint)Math.Max(1, Height >> level)));
            mips[level] = _texels.Span.Slice((int)_offsets![level], size).ToArray();
        }

        return mips;
    }
}

/// <summary>Which compressed formats the GPU can sample, so Basis textures are transcoded to one it has.</summary>
public readonly record struct TextureCaps(bool Bc, bool Astc)
{
    /// <summary>Nothing compressed: Basis textures become RGBA8.</summary>
    public static TextureCaps None => default;
}
