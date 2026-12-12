using System;
using System.IO;
using Weft.Content.Import;
using Weft.Content.Textures;
using Weft.Core.Graphics;
using Weft.Native.Ktx;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content.Tests;

/// <summary>What <see cref="TextureLoader"/> makes of the files textures are kept in: a portable <c>.wtex</c> is transcoded for the GPU as a KTX 2 file of UASTC is, RGBA8 and BC7 are read as they are.</summary>
public class TextureLoaderTests
{
    public TextureLoaderTests()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ktx2", name));

    private static byte[] Gradient(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                rgba[i] = (byte)(x * 255 / Math.Max(1, width - 1));
                rgba[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                rgba[i + 2] = (byte)(((x / 8) + (y / 8)) % 2 == 0 ? 200 : 60);
                rgba[i + 3] = 255;
            }
        }

        return rgba;
    }

    /// <summary>A texture of UASTC as the importer makes it, and the KTX 2 file the encoder made it from.</summary>
    private static (byte[] Wtex, byte[] Ktx2) Uastc(int size, bool srgb)
    {
        TextureData texture = new("g", srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, size, size, ImageDecoder.BuildMipChain(Gradient(size, size), size, size, srgb), srgb, SamplerData.Default);
        byte[] ktx2 = BasisEncoder.Encode(texture, normalMap: false);
        return (WtexFile.FromKtx2("g", ktx2), ktx2);
    }

    private static byte[] Raw(WtexPayload payload, int width, int height, int mips, WtexTraits flags, SamplerData? sampler = null)
    {
        var info = new WtexInfo { Width = width, Height = height, MipCount = mips, Payload = payload, Flags = flags, Sampler = sampler ?? SamplerData.Default };
        var levels = new ReadOnlyMemory<byte>[mips];
        for (int level = 0; level < mips; level++)
        {
            byte[] bytes = new byte[info.LevelSize(level)];
            new Random(level + 1).NextBytes(bytes);
            levels[level] = bytes;
        }

        return WtexFile.Write(info, levels);
    }

    [Theory]
    [InlineData(false, false, true, PixelFormat.R8G8B8A8Srgb)]
    [InlineData(false, false, false, PixelFormat.R8G8B8A8Unorm)]
    [InlineData(true, false, true, PixelFormat.Bc7SrgbBlock)]
    [InlineData(true, true, false, PixelFormat.Bc7UnormBlock)]            // BC wins over ASTC when both exist
    [InlineData(false, true, true, PixelFormat.Astc4X4SrgbBlock)]
    [InlineData(false, true, false, PixelFormat.Astc4X4UnormBlock)]
    public void APortableTextureIsTranscodedToTheBestFormatTheGpuHas(bool bc, bool astc, bool srgb, PixelFormat expected)
    {
        (byte[] wtex, byte[] ktx2) = Uastc(32, srgb);
        var caps = new TextureCaps(bc, astc);

        TextureData texture = TextureLoader.Load("t.wtex", wtex, srgb, caps);

        Assert.Equal((expected, srgb, 32, 32, 6), (texture.Format, texture.Srgb, texture.Width, texture.Height, texture.Mips.Count));
        // Exactly what the KTX 2 file it was made from gives.
        TextureData reference = Ktx2Loader.Load("t.ktx2", ktx2, srgb, caps, SamplerData.Default);
        Assert.Equal(reference.Format, texture.Format);
        for (int level = 0; level < reference.Mips.Count; level++)
        {
            Assert.Equal(reference.Mips[level], texture.Mips[level]);
        }
    }

    [Fact]
    public void Rgba8IsReadAsItIsWithTheSamplerOfTheFile()
    {
        var sampler = new SamplerData(TextureFilter.Nearest, false, TextureWrap.ClampToEdge, TextureWrap.Repeat);
        byte[] file = Raw(WtexPayload.Rgba8, 13, 7, 4, WtexTraits.Portable | WtexTraits.Srgb, sampler);
        WtexFile wtex = WtexFile.Read(file);

        TextureData texture = TextureLoader.Load("t.wtex", file, srgb: true, new TextureCaps(Bc: true, Astc: true));

        Assert.Equal((PixelFormat.R8G8B8A8Srgb, 13, 7, 4), (texture.Format, texture.Width, texture.Height, texture.Mips.Count));
        Assert.Equal(sampler, texture.Sampler);
        for (int level = 0; level < 4; level++)
        {
            Assert.Equal(wtex.ReadLevel(level).ToArray(), texture.Mips[level]);
        }

        Assert.Equal(PixelFormat.R8G8B8A8Unorm, TextureLoader.Load("t.wtex", file, srgb: false, TextureCaps.None).Format);
        Assert.Equal(SamplerData.Default, TextureLoader.Load("t.wtex", file, true, TextureCaps.None, SamplerData.Default).Sampler); // the caller's wins
    }

    [Fact]
    public void Bc7IsReadAsItIsWhenTheGpuHasBc()
    {
        byte[] file = Raw(WtexPayload.Bc7, 16, 16, 5, WtexTraits.Srgb);

        TextureData texture = TextureLoader.Load("t.wtex", file, srgb: true, new TextureCaps(Bc: true, Astc: false));

        Assert.Equal((PixelFormat.Bc7SrgbBlock, 5), (texture.Format, texture.Mips.Count));
        Assert.Equal(16 * 16, texture.Mips[0].Length);
        Assert.Equal(PixelFormat.Bc7UnormBlock, TextureLoader.Load("t.wtex", file, srgb: false, new TextureCaps(true, true)).Format);
        ContentException error = Assert.Throws<ContentException>(() => TextureLoader.Load("t.wtex", file, true, new TextureCaps(Bc: false, Astc: true)));
        Assert.Contains("t.wtex", error.Message, StringComparison.Ordinal);
        Assert.Contains("Bc7", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Bc5IsReadAsItIsWhenTheGpuHasBc()
    {
        byte[] file = Raw(WtexPayload.Bc5, 16, 16, 5, WtexTraits.NormalMapRG);

        TextureData texture = TextureLoader.Load("n.wtex", file, srgb: false, new TextureCaps(Bc: true, Astc: false));

        Assert.Equal((PixelFormat.Bc5UnormBlock, 5), (texture.Format, texture.Mips.Count));
        Assert.Equal(16 * 16, texture.Mips[0].Length);
        ContentException error = Assert.Throws<ContentException>(() => TextureLoader.Load("n.wtex", file, false, new TextureCaps(Bc: false, Astc: true)));
        Assert.Contains("n.wtex", error.Message, StringComparison.Ordinal);
        Assert.Contains("Bc5", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(WtexPayload.Bc6hU)]
    [InlineData(WtexPayload.Rgba16f)]
    public void AFormTheEngineDoesNotLoadYetIsRefused(WtexPayload payload)
    {
        byte[] file = Raw(payload, 8, 8, 1, payload is WtexPayload.Bc6hU or WtexPayload.Rgba16f ? WtexTraits.Hdr : WtexTraits.None);

        Assert.Contains(payload.ToString(), Assert.Throws<ContentException>(() => TextureLoader.Load("t.wtex", file, false, new TextureCaps(true, true))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ArraysCubeMapsAndVolumesAreRefusedLikeKtx2Ones()
    {
        var cube = new WtexInfo { Width = 8, Height = 8, Faces = 6, MipCount = 1, Payload = WtexPayload.Rgba8, Flags = WtexTraits.Cube };
        byte[] file = WtexFile.Write(cube, [new byte[cube.LevelSize(0)]]);

        Assert.Contains("cube map", Assert.Throws<ContentException>(() => TextureLoader.Load("c.wtex", file, true, TextureCaps.None)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KtxFilesLoadAsTheyAlwaysDid()
    {
        byte[] basis = Fixture("cyan_rgb_reference_basis.ktx2");

        Assert.True(TextureLoader.IsTexture(basis));
        Assert.False(TextureLoader.IsTexture("\u0089PNG...."u8));
        Assert.Equal(Ktx2Loader.IsSrgb("b", basis), TextureLoader.IsSrgb("b", basis));
        TextureData texture = TextureLoader.Load("cyan", basis, srgb: true, new TextureCaps(Bc: true, Astc: false));
        Assert.Equal(PixelFormat.Bc7SrgbBlock, texture.Format);
        Assert.Equal(SamplerData.Default, texture.Sampler);
    }

    [Fact]
    public void ATextureSaysItsColourSpace()
    {
        Assert.True(TextureLoader.IsSrgb("a", Uastc(16, srgb: true).Wtex));
        Assert.False(TextureLoader.IsSrgb("a", Uastc(16, srgb: false).Wtex));
        Assert.True(TextureLoader.IsSrgb("a", Raw(WtexPayload.Rgba8, 4, 4, 1, WtexTraits.Portable | WtexTraits.Srgb)));
        Assert.True(TextureLoader.IsTexture(Raw(WtexPayload.Rgba8, 4, 4, 1, WtexTraits.Portable)));
    }

    [Fact]
    public void ADamagedTextureIsAContentExceptionThatNamesIt()
    {
        byte[] file = Uastc(16, true).Wtex;

        Assert.Contains("broken.wtex", Assert.Throws<ContentException>(() => TextureLoader.Load("broken.wtex", file.AsMemory(0, file.Length - 40), true, TextureCaps.None)).Message, StringComparison.Ordinal);
        byte[] flipped = (byte[])file.Clone();
        flipped[^10] ^= 0xFF;
        Assert.Throws<ContentException>(() => TextureLoader.Load("flipped.wtex", flipped, true, TextureCaps.None));
        Assert.Throws<ContentException>(() => TextureLoader.Load("nothing", new byte[64], true, TextureCaps.None));
    }
}
