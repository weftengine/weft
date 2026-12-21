using System;
using System.Threading;
using Weft.Content.Textures;
using Weft.Core.Graphics;

namespace Weft.Content.Import;

/// <summary>
/// One texture of an import, from the bytes of its image to the bytes of its <c>.wtex</c>: decode, make smaller (<c>maxSize</c>), build the mips, encode. It says what it holds as it goes (<see cref="ImportJobs.Lease"/>):
/// the image file and the picture the decoder makes are the most, and they are gone before the encoder starts.
/// </summary>
internal static class TextureJob
{
    /// <summary>What a job starts from: the file of the image (dropped as soon as it is decoded, so that it is not held while the encoder runs) and what the job holds at its two stages.</summary>
    internal sealed class Input(byte[] file, long decodeBytes, long encodeBytes)
    {
        private byte[]? _file = file;

        /// <summary>The bytes held while the image is decoded and made smaller: the file, the picture and the chain it becomes.</summary>
        public long DecodeBytes { get; } = decodeBytes;

        /// <summary>The bytes held while the chain is encoded: the chain and the encoder's copy of it.</summary>
        public long EncodeBytes { get; } = encodeBytes;

        /// <summary>The file, once; the job does not keep it.</summary>
        public byte[] Take()
        {
            byte[] file = _file ?? throw new InvalidOperationException("The image file was taken already.");
            _file = null;
            return file;
        }
    }

    /// <summary>What the job for the image <paramref name="file"/> needs, worked out from its header (a file that is not one the decoder reads gets a size of 4096x4096, and fails when it is decoded).</summary>
    public static Input Plan(byte[] file, int maxSize, bool generateMips = true)
    {
        if (Ktx2Loader.IsKtx2(file))
        {
            long size = (long)file.Length * 8; // UASTC is a byte or two for every four texels of the picture; the transcoder makes RGBA8 of it
            return new Input(file, size, size);
        }

        if (!ImageDecoder.TryReadSize(file, out int width, out int height))
        {
            width = 4096;
            height = 4096;
        }

        (int fitWidth, int fitHeight) = ImageDecoder.FitSize(width, height, maxSize);
        long chain = PixelPyramid.SizeOf(fitWidth, fitHeight, generateMips ? PixelPyramid.FullChain(fitWidth, fitHeight) : 1);
        long decode = file.Length + (long)width * height * 4 + chain;
        long encode = 8 * chain + (1 << 20); // the chain, libktx's copy of it, the encoder's data for every block, and what comes out: about eight times the chain, measured on 2048x2048 colour textures
        return new Input(file, Math.Max(decode, encode), encode);
    }

    /// <summary>Runs the job; the lease is shrunk when the decoded picture is gone.</summary>
    public static byte[] Run(DeferredTexture texture, Input input, ImportJobs.Lease? lease, ImportSettings settings, bool normalMap, WtexSettings wtex, WtexWriteOptions? options, int threads)
    {
        byte[] file = input.Take();
        PixelPyramid pyramid;
        if (Ktx2Loader.IsKtx2(file))
        {
            TextureData decoded = Ktx2Loader.Load(texture.Name, file, texture.Srgb, TextureCaps.None, texture.Sampler);
            pyramid = PixelPyramid.From(decoded.Mips, decoded.Width, decoded.Height);
        }
        else
        {
            pyramid = ImageDecoder.DecodePyramid(texture.Name, file, texture.Srgb, generateMips: true, settings.MaxTextureSize);
        }

        file = [];
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false); // the file is a block of the large object heap that the collector would find later; the pictures are not on the heap at all
        lease?.Shrink(input.EncodeBytes);
        using (pyramid)
        {
            return TextureEncoder.Encode(texture.Name, pyramid, texture.Srgb, texture.Sampler, normalMap, settings.Compression, wtex, options, settings.RdoEnabled, threads);
        }
    }
}
