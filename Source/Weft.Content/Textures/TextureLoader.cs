using System;
using Weft.Core.Graphics;

namespace Weft.Content.Textures;

/// <summary>
/// Loads a texture from the bytes of a file the engine keeps textures in: an imported <c>.wtex</c> (<see cref="WtexFile"/>) or a KTX 2 file (<see cref="Ktx2Loader"/>, which is also what the textures embedded in
/// models are). A portable <c>.wtex</c> holding UASTC is made into a KTX 2 file in memory and transcoded by libktx to the best format the GPU samples (BC7, ASTC 4x4 or RGBA8), exactly as a KTX 2 file of
/// UASTC is; one holding RGBA8, or BC7 for a GPU with BC, is read as it is without libktx. Images (<c>.png</c>, <c>.jpg</c>) are not textures in this sense: <see cref="ImageDecoder"/> decodes them.
/// </summary>
public static class TextureLoader
{
    /// <summary>Whether the file starts like a <c>.wtex</c> or a KTX 2 file.</summary>
    public static bool IsTexture(ReadOnlySpan<byte> file) => WtexFile.IsWtex(file) || Ktx2Loader.IsKtx2(file);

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
                return Ktx2Loader.Load(name, wtex.ToKtx2(), srgb, caps, use);
            case WtexPayload.Rgba8:
                return Direct(name, wtex, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, srgb, use);
            case WtexPayload.Bc7 when caps.Bc:
                return Direct(name, wtex, srgb ? PixelFormat.Bc7SrgbBlock : PixelFormat.Bc7UnormBlock, srgb, use);
            default:
                throw new ContentException($"Texture '{name}' is stored as {info.Payload}, which this GPU cannot sample or the engine does not load.");
        }
    }

    /// <summary>A texture whose levels are what the GPU samples: each level is a copy of the file's.</summary>
    private static TextureData Direct(string name, WtexFile wtex, PixelFormat format, bool srgb, SamplerData sampler)
    {
        WtexInfo info = wtex.Info;
        var mips = new byte[info.MipCount][];
        for (int level = 0; level < mips.Length; level++)
        {
            mips[level] = wtex.ReadLevel(level).ToArray();
        }

        return new TextureData(name, format, info.Width, info.Height, mips, srgb, sampler);
    }
}
