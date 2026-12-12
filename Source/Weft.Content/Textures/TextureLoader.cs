using System;
using Weft.Core.Graphics;

namespace Weft.Content.Textures;

/// <summary>
/// Loads a texture from the bytes of a file the engine keeps textures in: an imported <c>.wtex</c> (<see cref="WtexFile"/>) or a KTX 2 file (<see cref="Ktx2Loader"/>, which is also what the textures embedded in
/// models are). A portable <c>.wtex</c> holding UASTC is made into a KTX 2 file in memory and transcoded by libktx to the best format the GPU samples (BC7, ASTC 4x4 or RGBA8), exactly as a KTX 2 file of
/// UASTC is; one holding RGBA8, or BC7 or BC4 for a GPU with BC (what a cooked game has, see <see cref="TextureCooker"/>), is read as it is without libktx, and uploaded from the file's own bytes. Images (<c>.png</c>, <c>.jpg</c>) are not textures in this sense: <see cref="ImageDecoder"/> decodes them.
/// </summary>
public static class TextureLoader
{
    /// <summary>Whether the file starts like a <c>.wtex</c> or a KTX 2 file.</summary>
    public static bool IsTexture(ReadOnlySpan<byte> file) => WtexFile.IsWtex(file) || Ktx2Loader.IsKtx2(file);

    /// <summary>
    /// The size in texels of the first level of the texture or image in <paramref name="file"/>, from its header alone (a <c>.wtex</c>'s <c>META</c>, a KTX 2 file's header, an image's header: <see cref="ImageDecoder.TryReadSize"/>):
    /// nothing is decoded or transcoded, so that a file that claims a huge picture can be refused before its pixels are allocated.
    /// </summary>
    /// <returns>False when the file is none of these or its header does not say.</returns>
    public static bool TryReadSize(ReadOnlyMemory<byte> file, out int width, out int height)
    {
        width = 0;
        height = 0;
        ReadOnlySpan<byte> head = file.Span;
        if (WtexFile.IsWtex(head))
        {
            try
            {
                WtexInfo info = WtexFile.Read(file).Info;
                width = info.Width;
                height = info.Height;
                return true;
            }
            catch (ContentException)
            {
                return false;
            }
        }

        if (Ktx2Loader.IsKtx2(head))
        {
            const int pixelWidth = 20;      // the header: identifier (12), vkFormat, typeSize, pixelWidth, pixelHeight, then the rest
            if (head.Length < pixelWidth + 8)
            {
                return false;
            }

            uint w = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head[pixelWidth..]);
            uint h = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head[(pixelWidth + 4)..]);
            width = (int)Math.Min(w, int.MaxValue);
            height = (int)Math.Min(h, int.MaxValue);
            return true;
        }

        return ImageDecoder.TryReadSize(head, out width, out height);
    }

    /// <summary>Whether the file says its colors are sRGB: the flag of a <c>.wtex</c>, the transfer function of a KTX 2 file.</summary>
    /// <exception cref="ContentException">It is not a readable texture file.</exception>
    public static bool IsSrgb(string name, ReadOnlyMemory<byte> file) =>
        WtexFile.IsWtex(file.Span) ? (WtexFile.Read(file, name).Info.Flags & WtexTraits.Srgb) != 0 : Ktx2Loader.IsSrgb(name, file.Span);

    /// <summary>The texture in <paramref name="file"/>.</summary>
    /// <param name="name">What the file is called in messages and in the result.</param>
    /// <param name="file">A <c>.wtex</c> or a KTX 2 file.</param>
    /// <param name="srgb">Whether the colors are sRGB (base color, emissive) or linear (normals, roughness…); it picks the sampled format, whatever the file says.</param>
    /// <param name="caps">The compressed formats the GPU samples.</param>
    /// <param name="sampler">How the texture is sampled; null for the file's own (the default for a KTX 2 file).</param>
    /// <exception cref="ContentException">The file is not a texture this engine loads (an array, a cube map, a 3D texture, a form the GPU cannot sample), or is damaged.</exception>
    public static TextureData Load(string name, ReadOnlyMemory<byte> file, bool srgb, TextureCaps caps, SamplerData? sampler = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!WtexFile.IsWtex(file.Span))
        {
            return Ktx2Loader.Load(name, file.Span, srgb, caps, sampler ?? SamplerData.Default);
        }

        WtexFile wtex = WtexFile.Read(file, name);
        WtexInfo info = wtex.Info;
        if (info.Layers > 1 || info.Faces > 1 || info.Depth > 1 || (info.Flags & (WtexTraits.Array | WtexTraits.Cube)) != 0)
        {
            throw new ContentException($"Texture '{name}' is an array, a cube map or a 3D texture; only 2D textures are supported.");
        }

        SamplerData use = sampler ?? info.Sampler;
        switch (info.Payload)
        {
            case WtexPayload.Uastc:
                if ((info.Flags & WtexTraits.NormalMapRG) != 0 && caps.Bc)
                {
                    return Ktx2Loader.Transcode(name, wtex.ToKtx2(), false, TextureTarget.Bc5, use, info.Group, info.LodBias);
                }

                return Ktx2Loader.Load(name, wtex.ToKtx2(), srgb, caps, use, info.Group, info.LodBias);
            case WtexPayload.Rgba8:
                return Direct(name, file, wtex, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, srgb, use);
            case WtexPayload.Bc7 when caps.Bc:
                return Direct(name, file, wtex, srgb ? PixelFormat.Bc7SrgbBlock : PixelFormat.Bc7UnormBlock, srgb, use);
            case WtexPayload.Bc5 when caps.Bc:
                return Direct(name, file, wtex, PixelFormat.Bc5UnormBlock, false, use);
            case WtexPayload.Bc4 when caps.Bc:
                return Direct(name, file, wtex, PixelFormat.Bc4UnormBlock, false, use);
            case WtexPayload.Bc7 or WtexPayload.Bc5 or WtexPayload.Bc4:
                throw new ContentException($"Texture '{name}' is stored as {info.Payload}, the form a cooked game gives a world texture (a model's texture, or an image whose import settings say group=\"{info.Group.ToString().ToLowerInvariant()}\"), "
                    + "and this GPU cannot sample block-compressed BC formats. An image that the user interface shows must not name a world group in its settings: leave the group out, or use group=\"ui\", and a cooked game keeps it portable or as RGBA8.");
            default:
                throw new ContentException($"Texture '{name}' is stored as {info.Payload}, which this GPU cannot sample or the engine does not load.");
        }
    }

    /// <summary>
    /// A texture whose levels are what the GPU samples, read without libktx and without a copy of each level: when no block is compressed (what a cooked game has) the levels are runs of <paramref name="file"/> itself,
    /// to be uploaded from it as it is; otherwise they are decoded into one buffer. Every block's checksum is verified either way.
    /// </summary>
    private static TextureData Direct(string name, ReadOnlyMemory<byte> file, WtexFile wtex, PixelFormat format, bool srgb, SamplerData sampler)
    {
        WtexInfo info = wtex.Info;
        ReadOnlyMemory<byte>[] levels = wtex.ReadLevels(); // decodes what is compressed and checks every checksum
        int block = FormatInfo.Block(format).BytesPerBlock;
        var offsets = new long[levels.Length];
        if (wtex.IsStoredRaw)
        {
            bool aligned = true;
            for (int level = 0; level < offsets.Length; level++)
            {
                offsets[level] = wtex.FileOffset(level);
                aligned &= offsets[level] % block == 0 && offsets[level] % 4 == 0;
            }

            if (aligned)
            {
                return new TextureData(name, format, info.Width, info.Height, file, offsets, srgb, sampler) { Group = info.Group, LodBias = info.LodBias };
            }
        }

        long total = 0;
        foreach (ReadOnlyMemory<byte> level in levels)
        {
            total += level.Length;
        }

        byte[] texels = new byte[total];
        long cursor = 0;
        for (int level = 0; level < levels.Length; level++)
        {
            offsets[level] = cursor;
            levels[level].CopyTo(texels.AsMemory((int)cursor));
            cursor += levels[level].Length;
        }

        return new TextureData(name, format, info.Width, info.Height, texels, offsets, srgb, sampler) { Group = info.Group, LodBias = info.LodBias };
    }
}
