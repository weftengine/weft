using Weft.Core.Graphics;
using System;
using System.Collections.Generic;
using Weft.Native.Ktx;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content;

/// <summary>Loads KTX 2 files. Basis Universal data (ETC1S and UASTC) is transcoded to the best format the GPU samples: BC7, ASTC 4x4, or RGBA8.</summary>
public static unsafe class Ktx2Loader
{
    /// <summary>The file magic of a KTX 2 file (<c>«KTX 20»\r\n\x1A\n</c>).</summary>
    public static ReadOnlySpan<byte> Magic => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsKtx2(ReadOnlySpan<byte> file) => file.StartsWith(Magic);

    /// <summary>Whether the file says its colors are sRGB: the transfer function in its data format descriptor, which holds for RGBA8 and for Basis Universal data alike.</summary>
    /// <exception cref="ContentException">It is not a readable KTX 2 file.</exception>
    public static bool IsSrgb(string name, ReadOnlySpan<byte> file)
    {
        Texture2* texture;
        Result result;
        fixed (byte* data = file)
        {
            result = KtxApi.Texture2CreateFromMemory(data, (nuint)file.Length, TextureCreateFlagBits.NoFlags, &texture);
        }

        if (result != Result.Success)
        {
            throw new ContentException($"Texture '{name}' is not a readable KTX 2 file: {result}");
        }

        try
        {
            return KtxApi.Texture2GetTransferFunction(texture) == KhrDfTransfer.Srgb;
        }
        finally
        {
            KtxApi.Texture2Destroy(texture);
        }
    }

    /// <param name="srgb">Whether the colors are sRGB (base color, emissive) or linear (normals, roughness…); it picks the sampled format, whatever the file says.</param>
    public static TextureData Load(string name, ReadOnlySpan<byte> file, bool srgb, TextureCaps caps, SamplerData sampler) =>
        Load(name, file, srgb, caps, sampler, null, Textures.WtexGroup.World, 0);

    internal static TextureData Load(string name, ReadOnlySpan<byte> file, bool srgb, TextureCaps caps, SamplerData sampler, Textures.WtexGroup group, sbyte lodBias) =>
        Load(name, file, srgb, caps, sampler, null, group, lodBias);

    /// <summary>Transcodes the Basis Universal data of a KTX 2 file to <paramref name="target"/>, whatever the GPU is: what a cooked game's textures are made with.</summary>
    /// <exception cref="ContentException">The file is not Basis Universal data, or is not a 2D texture or cannot be transcoded.</exception>
    internal static TextureData Transcode(
        string name,
        ReadOnlySpan<byte> file,
        bool srgb,
        TextureTarget target,
        SamplerData sampler,
        Textures.WtexGroup group = Textures.WtexGroup.World,
        sbyte lodBias = 0) =>
        Load(name, file, srgb, TextureCaps.None, sampler, target, group, lodBias);

    private static TextureData Load(
        string name,
        ReadOnlySpan<byte> file,
        bool srgb,
        TextureCaps caps,
        SamplerData sampler,
        TextureTarget? forced,
        Textures.WtexGroup group,
        sbyte lodBias)
    {
        Texture2* texture;
        Result result;
        fixed (byte* data = file)
        {
            result = KtxApi.Texture2CreateFromMemory(data, (nuint)file.Length, TextureCreateFlagBits.LoadImageData, &texture);
        }

        if (result != Result.Success)
        {
            throw new ContentException($"Texture '{name}' is not a readable KTX 2 file: {result}");
        }

        try
        {
            if (texture->NumLayers > 1 || texture->IsCubemap || texture->BaseDepth > 1)
            {
                throw new ContentException($"Texture '{name}' is an array, a cube map or a 3D texture; only 2D textures are supported.");
            }

            PixelFormat format;
            if (KtxApi.Texture2NeedsTranscoding(texture))
            {
                (TranscodeFmt target, format) = forced switch
                {
                    TextureTarget.Bc7 => (TranscodeFmt.TtfBc7Rgba, srgb ? PixelFormat.Bc7SrgbBlock : PixelFormat.Bc7UnormBlock),
                    TextureTarget.Bc5 => (TranscodeFmt.TtfBc5Rg, PixelFormat.Bc5UnormBlock),
                    TextureTarget.Bc4 => (TranscodeFmt.TtfBc4R, PixelFormat.Bc4UnormBlock),
                    TextureTarget.Rgba8 => (TranscodeFmt.TtfRgba32, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm),
                    _ => caps switch
                    {
                        { Bc: true } => (TranscodeFmt.TtfBc7Rgba, srgb ? PixelFormat.Bc7SrgbBlock : PixelFormat.Bc7UnormBlock),
                        { Astc: true } => (TranscodeFmt.TtfAstc4x4Rgba, srgb ? PixelFormat.Astc4X4SrgbBlock : PixelFormat.Astc4X4UnormBlock),
                        _ => (TranscodeFmt.TtfRgba32, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm),
                    },
                };
                result = KtxApi.Texture2TranscodeBasis(texture, target, 0);
                if (result != Result.Success)
                {
                    throw new ContentException($"Texture '{name}' could not be transcoded to {format}: {result}");
                }
            }
            else if (forced is not null)
            {
                throw new ContentException($"Texture '{name}' is not Basis Universal data: there is nothing to transcode.");
            }
            else
            {
                format = SampledFormat(name, (PixelFormat)texture->VkFormat, srgb, caps);
            }

            int width = checked((int)texture->BaseWidth);
            int height = checked((int)texture->BaseHeight);
            var mips = new List<byte[]>((int)texture->NumLevels);
            for (uint level = 0; level < texture->NumLevels; level++)
            {
                nuint offset;
                result = KtxApi.Texture2GetImageOffset(texture, level, 0, 0, &offset);
                if (result != Result.Success)
                {
                    throw new ContentException($"Texture '{name}' has no level {level}: {result}");
                }

                int size = checked((int)FormatInfo.LevelSize(format, (uint)Math.Max(1, width >> (int)level), (uint)Math.Max(1, height >> (int)level)));
                if ((ulong)offset + (ulong)size > texture->DataSize)
                {
                    throw new ContentException($"Texture '{name}': level {level} ({size} bytes at {offset}) is not inside the {texture->DataSize} bytes of its data.");
                }

                mips.Add(new ReadOnlySpan<byte>(texture->PData + offset, size).ToArray());
            }

            return new TextureData(name, format, width, height, mips, srgb, sampler) { Group = group, LodBias = lodBias };
        }
        finally
        {
            KtxApi.Texture2Destroy(texture);
        }
    }

    /// <summary>A file that already holds sampled data (uncompressed RGBA8, or BC7/ASTC blocks): use it as it is, if the GPU can.</summary>
    private static PixelFormat SampledFormat(string name, PixelFormat stored, bool srgb, TextureCaps caps)
    {
        switch (stored)
        {
            case PixelFormat.R8G8B8A8Unorm or PixelFormat.R8G8B8A8Srgb:
                return srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm;
            case PixelFormat.Bc7UnormBlock or PixelFormat.Bc7SrgbBlock when caps.Bc:
                return srgb ? PixelFormat.Bc7SrgbBlock : PixelFormat.Bc7UnormBlock;
            case PixelFormat.Bc5UnormBlock when caps.Bc:
                return PixelFormat.Bc5UnormBlock;
            case PixelFormat.Bc4UnormBlock when caps.Bc:
                return PixelFormat.Bc4UnormBlock;
            case PixelFormat.Astc4X4UnormBlock or PixelFormat.Astc4X4SrgbBlock when caps.Astc:
                return srgb ? PixelFormat.Astc4X4SrgbBlock : PixelFormat.Astc4X4UnormBlock;
            default:
                throw new ContentException($"Texture '{name}' is stored as {stored}, which this GPU cannot sample or the engine does not load.");
        }
    }
}

/// <summary>What libktx transcodes Basis Universal data to when a cooked game is made (the formats of <see cref="Textures.WtexPayload"/> that UASTC becomes).</summary>
internal enum TextureTarget
{
    /// <summary>BC7, four channels.</summary>
    Bc7,

    /// <summary>BC5, two channels (normal maps).</summary>
    Bc5,

    /// <summary>BC4, the red channel only.</summary>
    Bc4,

    /// <summary>Uncompressed 8-bit RGBA.</summary>
    Rgba8,
}
