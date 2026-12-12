using System;
using System.IO;
using System.Linq;
using Weft.Content.Import;
using Weft.Content.Textures;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Native.Ktx;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content.Tests;

/// <summary>The cooked form of a portable texture: what it is made into, what it keeps, and how the loader reads it without libktx and without a copy of each level.</summary>
public class TextureCookerTests
{
    private static readonly AssetUid s_uid = new(0x1234_5678_9ABC_DEF0);

    public TextureCookerTests()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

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

    /// <summary>A portable UASTC texture as the importer makes it (with a UID, an import hash and the settings given).</summary>
    private static byte[] Portable(int width, int height, bool srgb = true, WtexGroup group = WtexGroup.World, WtexChannels channels = WtexChannels.Rgba, WtexTraits flags = WtexTraits.None, SamplerData? sampler = null)
    {
        TextureData texture = new("g", srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, width, height, ImageDecoder.BuildMipChain(Gradient(width, height), width, height, srgb), srgb, sampler ?? SamplerData.Default);
        bool normal = (flags & WtexTraits.NormalMapRG) != 0;
        byte[] ktx2 = BasisEncoder.Encode(texture, normalMap: normal, normalMapRg: normal);
        var settings = new WtexSettings { Group = group, Channels = channels, Flags = flags, LodBias = -1, AlphaCutoff = 0.25f, Sampler = texture.Sampler };
        return WtexFile.FromKtx2("g", ktx2, settings, new WtexWriteOptions { Uid = s_uid, ImportHash = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray() });
    }

    private static byte[] Rgba8Portable(int width, int height, WtexTraits flags = WtexTraits.Portable | WtexTraits.Srgb)
    {
        var info = new WtexInfo { Width = width, Height = height, MipCount = WtexInfo.FullChain(Math.Max(width, height)), Payload = WtexPayload.Rgba8, Flags = flags };
        var levels = new ReadOnlyMemory<byte>[info.MipCount];
        for (int level = 0; level < levels.Length; level++)
        {
            byte[] bytes = new byte[info.LevelSize(level)];
            new Random(level + 7).NextBytes(bytes);
            levels[level] = bytes;
        }

        return WtexFile.Write(info, levels, new WtexWriteOptions { Uid = s_uid });
    }

    /// <summary>A texture that holds <paramref name="payload"/> with random bytes, as a GPU form. <paramref name="zstd"/> compresses its mip blocks.</summary>
    private static byte[] GpuForm(WtexPayload payload, int width, int height, int zstd = 0, WtexTraits flags = WtexTraits.None)
    {
        var info = new WtexInfo { Width = width, Height = height, MipCount = WtexInfo.FullChain(Math.Max(width, height)), Payload = payload, Flags = flags };
        var levels = new ReadOnlyMemory<byte>[info.MipCount];
        for (int level = 0; level < levels.Length; level++)
        {
            byte[] bytes = new byte[info.LevelSize(level)];
            if (zstd == 0)
            {
                new Random(level + 1).NextBytes(bytes); // what zstd cannot shrink is stored as it is, so a compressed form needs bytes that shrink
            }

            levels[level] = bytes;
        }

        return WtexFile.Write(info, levels, new WtexWriteOptions { ZstdLevel = zstd });
    }

    private static readonly TextureCaps s_bc = new(Bc: true, Astc: false);

    [Fact]
    public void ColourBecomesBc7AndKeepsEverythingElse()
    {
        byte[] portable = Portable(64, 40, flags: WtexTraits.AlphaCoverage, sampler: new SamplerData(TextureFilter.Nearest, true, TextureWrap.ClampToEdge, TextureWrap.MirroredRepeat));
        WtexInfo before = WtexFile.Read(portable).Info;

        byte[] cooked = TextureCooker.Cook("g.wtex", portable, TextureProfile.Desktop);

        WtexFile file = WtexFile.Read(cooked, "cooked");
        Assert.False(file.Info.IsPortable);
        Assert.Equal(WtexPayload.Bc7, file.Info.Payload);
        Assert.Equal(before with { Payload = WtexPayload.Bc7, Flags = before.Flags & ~WtexTraits.Portable }, file.Info);
        Assert.Equal(WtexTraits.Srgb | WtexTraits.AlphaCoverage, file.Info.Flags);
        Assert.Equal(s_uid, file.Uid);
        Assert.Equal(WtexFile.Read(portable).ImportHash.ToArray(), file.ImportHash.ToArray());
        Assert.True(file.IsStoredRaw);
        Assert.Equal(7, file.Info.MipCount);
        Assert.Equal(64 / 4 * (40 / 4) * 16, file.ReadLevel(0).Length);
    }

    [Fact]
    public void TheLevelsAreWhatLibktxTranscodesTo()
    {
        byte[] portable = Portable(48, 48);

        WtexFile file = WtexFile.Read(TextureCooker.Cook("g.wtex", portable, TextureProfile.Desktop));

        TextureData reference = TextureLoader.Load("g", portable, srgb: true, s_bc);
        Assert.Equal(PixelFormat.Bc7SrgbBlock, reference.Format);
        for (int level = 0; level < reference.Mips.Count; level++)
        {
            Assert.Equal(reference.Mips[level], file.ReadLevel(level).ToArray());
        }
    }

    [Fact]
    public void AMaskOfOneChannelBecomesBc4()
    {
        byte[] portable = Portable(32, 32, srgb: false, channels: WtexChannels.R);

        byte[] cooked = TextureCooker.Cook("m.wtex", portable, TextureProfile.Desktop);
        WtexFile file = WtexFile.Read(cooked);

        Assert.Equal((WtexPayload.Bc4, WtexChannels.R, WtexTraits.None), (file.Info.Payload, file.Info.Channels, file.Info.Flags));
        Assert.Equal(32 / 4 * (32 / 4) * 8, file.ReadLevel(0).Length);
        TextureData loaded = TextureLoader.Load("m", cooked, srgb: false, s_bc);
        Assert.Equal(PixelFormat.Bc4UnormBlock, loaded.Format);
    }

    [Fact]
    public void ATextureOfTheUserInterfaceStaysRgba8()
    {
        byte[] portable = Portable(32, 32, group: WtexGroup.Ui);

        WtexFile file = WtexFile.Read(TextureCooker.Cook("u.wtex", portable, TextureProfile.Desktop));

        Assert.Equal((WtexPayload.Rgba8, WtexTraits.Srgb, WtexGroup.Ui), (file.Info.Payload, file.Info.Flags, file.Info.Group));
        // It loads where nothing compressed is sampled: no BC, no ASTC.
        TextureData loaded = TextureLoader.Load("u", TextureCooker.Cook("u.wtex", portable, TextureProfile.Desktop), srgb: true, TextureCaps.None);
        Assert.Equal(PixelFormat.R8G8B8A8Srgb, loaded.Format);
        Assert.Equal(TextureLoader.Load("u", portable, srgb: true, TextureCaps.None).Mips[0], loaded.Mips[0]);
    }

    [Fact]
    public void AnRgba8TextureKeepsItsPixelsAndLosesOnlyThePortableFlag()
    {
        byte[] portable = Rgba8Portable(13, 9);

        WtexFile cooked = WtexFile.Read(TextureCooker.Cook("r.wtex", portable, TextureProfile.Desktop));
        WtexFile before = WtexFile.Read(portable);

        Assert.Equal(before.Info with { Flags = WtexTraits.Srgb }, cooked.Info);
        for (int level = 0; level < before.Info.MipCount; level++)
        {
            Assert.Equal(before.ReadLevel(level).ToArray(), cooked.ReadLevel(level).ToArray());
        }
    }

    [Fact]
    public void ANormalMapIsCookedToBc5()
    {
        byte[] portable = Portable(32, 32, srgb: false, flags: WtexTraits.NormalMapRG);

        byte[] cooked = TextureCooker.Cook("n.wtex", portable, TextureProfile.Desktop);
        WtexFile file = WtexFile.Read(cooked);

        Assert.Equal((WtexPayload.Bc5, WtexTraits.NormalMapRG), (file.Info.Payload, file.Info.Flags));
        Assert.Equal(PixelFormat.Bc5UnormBlock, TextureLoader.Load("n.wtex", portable, srgb: false, new TextureCaps(Bc: true, Astc: false)).Format);
        Assert.Equal(PixelFormat.Bc5UnormBlock, TextureLoader.Load("n.wtex", cooked, srgb: false, new TextureCaps(Bc: true, Astc: false)).Format);
        Assert.Equal(PixelFormat.Astc4X4UnormBlock, TextureLoader.Load("n.wtex", portable, srgb: false, new TextureCaps(Bc: false, Astc: true)).Format);
    }

    [Fact]
    public void TheCookedFormIsTheSameBytesEveryTime()
    {
        byte[] portable = Portable(40, 24);

        Assert.Equal(TextureCooker.Cook("a", portable, TextureProfile.Desktop), TextureCooker.Cook("b", portable, TextureProfile.Desktop));
    }

    [Fact]
    public void ATextureThatIsNotPortableIsNotCooked()
    {
        byte[] gpu = GpuForm(WtexPayload.Bc7, 16, 16);

        Assert.False(TextureCooker.NeedsCooking(gpu, "a"));
        Assert.True(TextureCooker.NeedsCooking(Portable(16, 16), "a"));
        Assert.False(TextureCooker.NeedsCooking("<Scene/>"u8.ToArray(), "a"));
        Assert.Throws<ContentException>(() => TextureCooker.Cook("a", gpu, TextureProfile.Desktop));
    }

    [Fact]
    public void ArraysAndCubeMapsAreRefusedByName()
    {
        var info = new WtexInfo { Width = 8, Height = 8, Faces = 6, MipCount = 1, Payload = WtexPayload.Rgba8, Flags = WtexTraits.Cube | WtexTraits.Portable };
        byte[] cube = WtexFile.Write(info, [new byte[info.LevelSize(0)]]);

        Assert.Contains("cube.wtex", Assert.Throws<ContentException>(() => TextureCooker.Cook("cube.wtex", cube, TextureProfile.Desktop)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCacheNameChangesWithTheFileTheProfileAndTheTranscoder()
    {
        byte[] a = Portable(16, 16);
        byte[] b = Portable(16, 16, srgb: false);

        string name = TextureCooker.CacheName(a, TextureProfile.Desktop);

        Assert.Equal(name, TextureCooker.CacheName(a.ToArray(), TextureProfile.Desktop));
        Assert.NotEqual(name, TextureCooker.CacheName(b, TextureProfile.Desktop));
        Assert.Matches("^[0-9a-f]{32}\\.wtex$", name);
        // The version of the transcoder is in the key: a hash without it would be the same for another version.
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        sha.AppendData(System.Text.Encoding.UTF8.GetBytes("desktop\n"));
        sha.AppendData(a);
        Assert.NotEqual(Convert.ToHexStringLower(sha.GetHashAndReset().AsSpan(0, 16)) + ".wtex", name);
        Assert.Contains(BasisEncoder.KtxVersion, TextureCooker.TranscoderVersion, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDescriptionOfTheCookedFormIsWhatCookWrites()
    {
        byte[] portable = Portable(40, 24, flags: WtexTraits.AlphaCoverage);
        WtexInfo before = WtexFile.Read(portable).Info;

        Assert.Equal(TextureCooker.CookedInfo(before, TextureProfile.Desktop), WtexFile.Read(TextureCooker.Cook("a", portable, TextureProfile.Desktop)).Info);
        Assert.Equal(WtexPayload.Bc7, TextureCooker.CookedInfo(before, TextureProfile.Desktop).Payload);
    }

    [Fact]
    public void TheKeyOfACachedFormHoldsAFingerprintOfWhatEachKindOfTextureBecomes()
    {
        Assert.Matches("targets [0-9a-f]{8}$", TextureCooker.TranscoderVersion);
    }

    [Fact]
    public void OnlyATwoDimensionalTextureCanBeCooked()
    {
        var plain = new WtexInfo { Width = 8, Height = 8, MipCount = 1, Payload = WtexPayload.Rgba8 };

        Assert.True(TextureCooker.CanCook(plain));
        Assert.False(TextureCooker.CanCook(plain with { Faces = 6, Flags = WtexTraits.Cube }));
        Assert.False(TextureCooker.CanCook(plain with { Layers = 2, Flags = WtexTraits.Array }));
        Assert.False(TextureCooker.CanCook(plain with { Depth = 4 }));
    }

    [Fact]
    public void APackedTextureHasASizeAndAsManyLevelsAsItsSizeHas()
    {
        byte[] bytes = new byte[4096];
        // 4x4 BC7 has 3 levels (4x4, 2x2, 1x1), each one block of 16 bytes.
        Assert.NotNull(new TextureData("t", PixelFormat.Bc7UnormBlock, 4, 4, bytes, [0, 16, 32], false, SamplerData.Default));
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 4, 4, bytes, [0, 16, 32, 48], false, SamplerData.Default));
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 0, 4, bytes, [0], false, SamplerData.Default));
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 4, -1, bytes, [0], false, SamplerData.Default));
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.R8G8B8A8Unorm, 65536, 1, bytes, new long[17], false, SamplerData.Default));
    }

    // ---- Reading a GPU form ----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(WtexPayload.Bc7, 16, PixelFormat.Bc7UnormBlock)]
    [InlineData(WtexPayload.Bc4, 8, PixelFormat.Bc4UnormBlock)]
    [InlineData(WtexPayload.Rgba8, 4, PixelFormat.R8G8B8A8Unorm)]
    public void EveryLevelStartsWhereItsFormatNeedsAndEndsInsideTheFile(WtexPayload payload, int blockBytes, PixelFormat format)
    {
        foreach ((int width, int height) in new[] { (256, 256), (13, 7), (1, 1), (3, 130), (4096, 4), (60, 60) })
        {
            byte[] file = GpuForm(payload, width, height);
            WtexFile wtex = WtexFile.Read(file);

            TextureData texture = TextureLoader.Load("t.wtex", file, srgb: false, s_bc);

            Assert.True(texture.IsPacked);
            Assert.Equal(format, texture.Format);
            Assert.Equal(wtex.Info.MipCount, texture.LevelCount);
            for (int level = 0; level < texture.LevelCount; level++)
            {
                long offset = texture.LevelOffsets[level];
                Assert.Equal(0, offset % blockBytes);
                Assert.Equal(0, offset % 4);
                Assert.Equal(wtex.Info.LevelSize(level), (long)FormatInfo.LevelSize(format, (uint)Math.Max(1, width >> level), (uint)Math.Max(1, height >> level)));
                // The bytes at that offset of the file are the level of the texture.
                Assert.True(texture.Texels.Span.Slice((int)offset, (int)wtex.Info.LevelSize(level)).SequenceEqual(wtex.ReadLevel(level).Span), $"{width}x{height} level {level}");
            }
        }
    }

    [Fact]
    public void AGpuFormIsUploadedFromTheFileItselfWithTheTailsSmallLevelsAfterTheirBlock()
    {
        byte[] file = GpuForm(WtexPayload.Bc7, 512, 512);
        WtexFile wtex = WtexFile.Read(file);

        TextureData texture = TextureLoader.Load("t.wtex", file, srgb: true, s_bc);

        Assert.True(wtex.IsStoredRaw);
        Assert.True(wtex.TailMip > 0 && wtex.TailMip < wtex.Info.MipCount - 1, "the tail holds several levels and the larger ones have blocks of their own");
        Assert.Equal(file.Length, texture.Texels.Length); // the whole file is the buffer: nothing was copied
        for (int level = wtex.TailMip; level < wtex.Info.MipCount; level++)
        {
            Assert.Equal(wtex.Container.Blocks[1].Offset + wtex.TailOffset(level), texture.LevelOffsets[level]);
        }

        for (int level = 0; level < wtex.TailMip; level++)
        {
            Assert.Equal(wtex.Container.Blocks[1 + (wtex.TailMip - level)].Offset, texture.LevelOffsets[level]);
            Assert.Equal(0, texture.LevelOffsets[level] % 4096);
        }
    }

    [Fact]
    public void ACompressedGpuFormIsDecodedIntoOneBufferWithTightlyPackedLevels()
    {
        byte[] file = GpuForm(WtexPayload.Bc7, 512, 512, zstd: 3);
        WtexFile wtex = WtexFile.Read(file);

        TextureData texture = TextureLoader.Load("t.wtex", file, srgb: false, s_bc);

        Assert.False(wtex.IsStoredRaw);
        Assert.True(texture.IsPacked);
        long expected = 0;
        for (int level = 0; level < wtex.Info.MipCount; level++)
        {
            Assert.Equal(expected, texture.LevelOffsets[level]);
            Assert.Equal(wtex.ReadLevel(level).ToArray(), texture.Mips[level]);
            expected += wtex.Info.LevelSize(level);
        }

        Assert.Equal(expected, texture.Texels.Length);
    }

    [Fact]
    public void ThePackedLevelsAreTheSameAsTheMipsOfAnArrayTexture()
    {
        byte[] file = GpuForm(WtexPayload.Rgba8, 32, 32);

        TextureData packed = TextureLoader.Load("t.wtex", file, srgb: true, TextureCaps.None);

        Assert.True(packed.IsPacked);
        Assert.Equal(6, packed.Mips.Count);
        Assert.Equal(32 * 32 * 4, packed.Mips[0].Length);
        Assert.Same(packed.Mips, packed.Mips); // made once
    }

    [Fact]
    public void ABufferThatDoesNotHoldTheLevelsIsRefusedWhenTheTextureIsMade()
    {
        byte[] bytes = new byte[100];
        Assert.NotNull(new TextureData("t", PixelFormat.Bc7UnormBlock, 8, 8, bytes, [0], false, SamplerData.Default));                                // 4 blocks of 16 bytes at 0: fits
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 8, 8, bytes, [48], false, SamplerData.Default));       // runs off the end
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 8, 8, bytes, [8], false, SamplerData.Default));        // not at a block
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 8, 8, bytes, [-16], false, SamplerData.Default));
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 8, 8, bytes, [200], false, SamplerData.Default));      // past it
        Assert.Throws<ArgumentException>(() => new TextureData("t", PixelFormat.Bc7UnormBlock, 8, 8, bytes, [], false, SamplerData.Default));
    }

    // ---- Hostile files ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(WtexPayload.Bc7)]
    [InlineData(WtexPayload.Bc4)]
    public void AGpuFormTheGpuCannotSampleIsAClearError(WtexPayload payload)
    {
        byte[] file = GpuForm(payload, 16, 16);

        foreach (TextureCaps caps in new[] { TextureCaps.None, new TextureCaps(Bc: false, Astc: true) })
        {
            ContentException error = Assert.Throws<ContentException>(() => TextureLoader.Load("cooked.wtex", file, false, caps));
            Assert.Contains("cooked.wtex", error.Message, StringComparison.Ordinal);
            Assert.Contains(payload.ToString(), error.Message, StringComparison.Ordinal);
            Assert.Contains("group=", error.Message, StringComparison.Ordinal); // it says what to do for a texture the interface shows
        }
    }

    [Fact]
    public void ADamagedLevelOfAGpuFormIsFoundBeforeAnythingIsUploaded()
    {
        byte[] file = GpuForm(WtexPayload.Bc7, 128, 128);
        WtexFile wtex = WtexFile.Read(file);
        foreach (int level in new[] { 0, wtex.TailMip, wtex.Info.MipCount - 1 })
        {
            byte[] damaged = (byte[])file.Clone();
            damaged[(int)wtex.FileOffset(level) + 5] ^= 0x40;

            ContentException error = Assert.Throws<ContentException>(() => TextureLoader.Load("d.wtex", damaged, false, s_bc));
            Assert.Contains("d.wtex", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ATruncatedGpuFormIsRefused()
    {
        byte[] file = GpuForm(WtexPayload.Bc7, 128, 128);

        foreach (int length in new[] { 0, 10, 63, 64, 200, file.Length / 2, file.Length - 1 })
        {
            Assert.Throws<ContentException>(() => TextureLoader.Load("t.wtex", file.AsMemory(0, length), false, s_bc));
        }
    }

    [Fact]
    public void FlippingBytesOfACookedFileOnlyEverGivesAContentException()
    {
        byte[] file = TextureCooker.Cook("g", Portable(32, 32), TextureProfile.Desktop);
        var random = new Random(5);
        for (int round = 0; round < 300; round++)
        {
            byte[] mutated = (byte[])file.Clone();
            int flips = 1 + random.Next(3);
            for (int i = 0; i < flips; i++)
            {
                mutated[random.Next(mutated.Length)] ^= (byte)(1 << random.Next(8));
            }

            try
            {
                _ = TextureLoader.Load("f", mutated, true, s_bc);
            }
            catch (ContentException)
            {
                // refused: the right answer for a file that is not the file
            }
        }
    }
}
