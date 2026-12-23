using Weft.Core.Graphics;
using System;
using System.Collections.Generic;
using Weft.Native.Ktx;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content.Import;

/// <summary>How an imported texture is stored: GPU-compressed (Basis Universal UASTC inside KTX 2, transcoded when it is loaded) or as 8-bit RGBA.</summary>
public enum TextureCompression
{
    /// <summary>Basis Universal UASTC: one file for every platform, transcoded at load to BC7, BC5, BC4, ASTC 4x4 or RGBA8, whichever the GPU samples.</summary>
    Uastc = 0,

    /// <summary>8-bit RGBA, with the levels compressed by zstd in the file (<see cref="Ktx2Writer"/>). Every GPU samples it; it takes four times the memory.</summary>
    None = 1,
}

/// <summary>
/// Encodes an RGBA8 texture and its mip chain as UASTC in a KTX 2 file, with libktx's Basis Universal encoder, and supercompresses the levels with zstd. The blocks go through RDO (rate-distortion optimization, which makes them
/// compress better) only when it is asked for (<c>rdo="true"</c> in the import settings): it takes about three quarters of the encoder's time for a file 1% to 12% smaller after zstd. A color or data texture and a normal map
/// get different settings: normal maps never use RDO and take a slower, more accurate encoder level, because errors in a normal are visible as lighting noise. Two-channel normal maps (<c>normalMapRg</c>) mirror G into A so
/// libktx's BC5 transcoder extracts (R, G), while non-BC fallbacks still read (R, G). The encoder is slow, which is what the import cache is for; it is deterministic.
/// </summary>
public static unsafe class BasisEncoder
{
    /// <summary>What the encoder does, for the import key: change it and the textures are imported again.</summary>
    public const string Settings = "uastc color level 2 / rdo (quality 1.0) only when asked for, never on normal maps / normal level 3 / zstd 18 / ktx " + KtxVersion;

    /// <summary>The version of libktx (and the Basis Universal encoder and transcoder in it) that is vendored.</summary>
    public const string KtxVersion = "4.4.2";

    private const int ZstdLevel = 18;

    /// <summary>
    /// The number of threads the encoder is given when the texture goes through RDO: always exactly four. Its output depends on the number of threads (the rate-distortion pass splits the blocks between them: one, two and
    /// three threads each make another file, measured with libktx 4.4.2; 4, 8 and 28 made the same bytes on Linux, but 16 sometimes made other bytes than 4 on Windows), so the count is fixed and a texture is the same bytes
    /// on every machine and with any number of textures encoded at once. Without RDO the bytes are the same on any number of threads (<see cref="MinimumThreadsWithoutRdo"/>).
    /// </summary>
    public const int MinimumThreads = 4;

    /// <summary>The fewest threads the encoder is given when the texture does not go through RDO: one, because the bytes do not depend on the number of threads.</summary>
    public const int MinimumThreadsWithoutRdo = 1;

    /// <summary>Whether a texture goes through RDO: when it is asked for, and it is not a normal map (their errors show as lighting noise).</summary>
    /// <param name="rdo">Whether the import settings ask for RDO.</param>
    /// <param name="normalMap">Whether the texture is a normal map.</param>
    public static bool UsesRdo(bool rdo, bool normalMap) => rdo && !normalMap;

    /// <summary>The fewest threads the encoder is given for a texture (<see cref="MinimumThreads"/> with RDO, <see cref="MinimumThreadsWithoutRdo"/> without), whatever else the machine has to offer.</summary>
    /// <param name="rdo">Whether the import settings ask for RDO.</param>
    /// <param name="normalMap">Whether the texture is a normal map.</param>
    public static int MinimumThreadsFor(bool rdo, bool normalMap = false) => UsesRdo(rdo, normalMap) ? MinimumThreads : MinimumThreadsWithoutRdo;

    /// <summary>The smallest side a texture is compressed at: UASTC works in 4x4 blocks, and a smaller texture would only grow.</summary>
    public const int MinimumSize = 4;

    /// <summary>Encodes <paramref name="texture"/> to UASTC KTX 2; when <paramref name="normalMapRg"/> is true, copies G to A so libktx's BC5 transcoder extracts (R, G). With <paramref name="rdo"/> the blocks go through RDO (a normal map never does).</summary>
    /// <exception cref="ContentException">The texture is not RGBA8 or its levels are not the sizes of a mip chain, or the encoder failed.</exception>
    public static byte[] Encode(TextureData texture, bool normalMap, bool normalMapRg = false, bool rdo = false)
    {
        if (texture.Format != PixelFormat.R8G8B8A8Srgb && texture.Format != PixelFormat.R8G8B8A8Unorm)
        {
            throw new ContentException($"Texture '{texture.Name}' is {texture.Format}; only RGBA8 is encoded.");
        }

        IReadOnlyList<byte[]> mips = texture.Mips;
        for (int level = 0; level < mips.Count; level++)
        {
            int expected = Math.Max(1, texture.Width >> level) * Math.Max(1, texture.Height >> level) * 4;
            if (mips[level].Length != expected)
            {
                throw new ContentException($"Texture '{texture.Name}': level {level} has {mips[level].Length} bytes, not {expected}.");
            }
        }

        using PixelPyramid pyramid = PixelPyramid.From(mips, texture.Width, texture.Height);
        return Encode(texture.Name, pyramid, texture.Format, normalMap, normalMapRg, rdo, Environment.ProcessorCount);
    }

    /// <summary>
    /// Encodes the levels of <paramref name="pyramid"/>, which the encoder may change (a two-channel normal map has its G copied to A in place, so that no second copy of the chain is made).
    /// </summary>
    /// <param name="name">What the texture is called in messages.</param>
    /// <param name="pyramid">The levels, RGBA8.</param>
    /// <param name="format">The sRGB or the unorm RGBA8 format: what the colors mean.</param>
    /// <param name="normalMap">Whether it is a normal map (the settings that keep normals accurate).</param>
    /// <param name="normalMapRg">Whether it is a two-channel normal map (G is copied to A).</param>
    /// <param name="rdo">Whether the blocks go through RDO (ignored for a normal map).</param>
    /// <param name="threads">How many threads the encoder may use for this texture without RDO (at least one); with RDO it uses exactly <see cref="MinimumThreads"/>. The bytes are the same whatever it is.</param>
    internal static byte[] Encode(string name, PixelPyramid pyramid, PixelFormat format, bool normalMap, bool normalMapRg, bool rdo, int threads)
    {
        var info = new TextureCreateInfo
        {
            VkFormat = (uint)format,
            BaseWidth = (uint)pyramid.Width,
            BaseHeight = (uint)pyramid.Height,
            BaseDepth = 1,
            NumDimensions = 2,
            NumLevels = (uint)pyramid.LevelCount,
            NumLayers = 1,
            NumFaces = 1,
        };
        Texture2* ktx;
        Check(name, "create the texture", KtxApi.Texture2Create(&info, TextureCreateStorageEnum.AllocStorage, &ktx));
        try
        {
            for (int level = 0; level < pyramid.LevelCount; level++)
            {
                if (normalMapRg)
                {
                    CopyGreenToAlpha(pyramid.Level(level));
                }

                Check(name, $"set level {level}", ktx->Vtbl->SetImageFromMemory((Texture*)ktx, (uint)level, 0, 0, pyramid.LevelPointer(level), (nuint)pyramid.Level(level).Length));
            }

            var parameters = new BasisParams
            {
                StructSize = (uint)sizeof(BasisParams),
                Uastc = true,
                ThreadCount = (uint)(UsesRdo(rdo, normalMap) ? MinimumThreads : Math.Max(MinimumThreadsWithoutRdo, threads)),   // RDO: exactly MinimumThreads, whatever is offered
                UastcFlags = normalMap ? (uint)UastcLevel.Slower : (uint)UastcLevel.Default,
                UastcRDO = UsesRdo(rdo, normalMap),
                UastcRDOQualityScalar = 1f,
                UastcRDONoMultithreading = true, // the same bytes whatever the number of cores
            };
            Check(name, "encode it", KtxApi.Texture2CompressBasisEx(ktx, &parameters));
            Check(name, "compress it with zstd", KtxApi.Texture2DeflateZstd(ktx, ZstdLevel));

            byte* bytes;
            nuint size;
            Check(name, "write it", KtxApi.Texture2WriteToMemory(ktx, &bytes, &size));
            try
            {
                return new ReadOnlySpan<byte>(bytes, checked((int)size)).ToArray();
            }
            finally
            {
                Free(bytes);
            }
        }
        finally
        {
            KtxApi.Texture2Destroy(ktx);
        }
    }

    // ktx_pack_uastc_flag_bits_e: the speed against quality level in the low bits.
    private enum UastcLevel : uint
    {
        Default = 2,
        Slower = 3,
    }

    private static void Check(string name, string what, Result result)
    {
        if (result != Result.Success)
        {
            throw new ContentException($"Texture '{name}': could not {what}: {result}.");
        }
    }

    /// <summary>libktx's cTFBC5_RG reads UASTC channels 0 (R) and 3 (A), so two-channel normal maps mirror G into A before encoding.</summary>
    private static void CopyGreenToAlpha(Span<byte> rgba)
    {
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            rgba[i + 3] = rgba[i + 1];
        }
    }

    /// <summary>libktx allocated the file with malloc.</summary>
    private static void Free(byte* bytes) => System.Runtime.InteropServices.NativeMemory.Free(bytes);
}
