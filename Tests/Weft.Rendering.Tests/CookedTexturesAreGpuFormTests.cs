using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Content.Import;
using Weft.Content.Textures;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Weft.Native.Ktx;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Rendering.Tests;

/// <summary>
/// A texture of a cooked game is in the form the GPU samples, and is uploaded from the bytes of its file: on a device (the software one in CI) it samples as the portable texture it was cooked from does, and as the
/// image it was made from within what BC7 gives.
/// </summary>
public class CookedTexturesAreGpuFormTests(GpuFixture gpu) : GpuTest(gpu)
{
    /// <summary>What BC7 (or RGBA8) transcoded from a UASTC encoding may differ from the source by, per channel out of 255 at the centre of a texel. Measured on the software device: 2 at most, 0.4 on average; the bound leaves room for other devices.</summary>
    private const int MaxChannelError = 8;

    /// <summary>And the mean over the texels and channels.</summary>
    private const double MeanChannelError = 2.0;

    private const int Size = 32;

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public uint Texture;
        public uint Sampler;
        public uint Width;
        public uint Height;
        public ulong Output;
    }

    private const string Shader = """
        #include "common.slang"

        struct Push { uint texture2D; uint sampler; uint width; uint height; float4* output; };
        [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

        [shader("compute")] [numthreads(8, 8, 1)]
        void sampleMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.width || id.y >= push.height)
            {
                return;
            }

            float2 uv = (float2(id.xy) + 0.5) / float2(push.width, push.height);
            push.output[id.y * push.width + id.x] = gTextures[push.texture2D].SampleLevel(gSamplers[push.sampler], uv, 0);
        }
        """;

    private static string ShaderDirectory()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                return Path.Combine(directory, "Source", "Weft.Rendering", "Shaders");
            }
        }

        throw new InvalidOperationException("Weft.slnx not found above the test output.");
    }

    private static byte[] Gradient(int width = Size, int height = Size)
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

    /// <summary>The portable texture the importer makes of the gradient (linear: the samples are compared with its bytes).</summary>
    private static byte[] Portable(WtexGroup group = WtexGroup.World, int width = Size, int height = Size, bool srgb = false, WtexChannels channels = WtexChannels.Rgba)
    {
        TextureData texture = new("g", srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, width, height, ImageDecoder.BuildMipChain(Gradient(width, height), width, height, srgb), srgb, SamplerData.Default);
        return WtexFile.FromKtx2("g", BasisEncoder.Encode(texture, normalMap: false), new WtexSettings { Group = group, Channels = channels });
    }

    /// <summary>The texture, uploaded the way a model's is, sampled at the centre of each of its texels at the first level.</summary>
    private float[] Sample(TextureData texture) => Sample(texture, texture.Width, texture.Height);

    private float[] Sample(TextureData texture, int width, int height)
    {
        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderDirectory()] });
        CompiledShader shader = compiler.CompileSource("cooked-texture", Shader);
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code("sampleMain"), "sample cooked");
        using GpuImage image = GpuTextureUpload.Upload(Device, texture);
        using GpuSampler sampler = Device.CreateSampler(SamplerDescription.NearestClamp, "nearest");
        using GpuBuffer output = Device.CreateBuffer((ulong)(width * height * 16), BufferUsage.Storage, MemoryKind.DeviceLocal, "output");
        uint imageSlot = Device.Bindless.AddSampledImage(image);
        uint samplerSlot = Device.Bindless.AddSampler(sampler);
        var push = new Push { Texture = imageSlot, Sampler = samplerSlot, Width = (uint)width, Height = (uint)height, Output = output.Address };

        Device.Immediate.Submit(recorder =>
        {
            recorder.Barriers([], [new BufferBarrier(output, BufferState.Undefined, BufferState.ShaderWrite)]);
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(push);
            recorder.Dispatch((uint)((width + 7) / 8), (uint)((height + 7) / 8));
        });

        float[] values = new float[width * height * 4];
        Buffer.BlockCopy(Device.ReadBuffer(output, 0, values.Length * 4), 0, values, 0, values.Length * 4);
        Device.Bindless.RemoveSampledImage(imageSlot);
        Device.Bindless.RemoveSampler(samplerSlot);
        return values;
    }

    private TextureCaps Caps => new(Device.SupportsBc, Device.SupportsAstc);

    private void RequireBc()
    {
        if (!Device.SupportsBc)
        {
            Assert.Skip("This device does not sample BC formats.");
        }
    }

    public static (double Mean, int Max) Error(float[] sampled, byte[] source)
    {
        double sum = 0;
        int max = 0;
        for (int i = 0; i < source.Length; i++)
        {
            int difference = Math.Abs((int)Math.Round(sampled[i] * 255f) - source[i]);
            sum += difference;
            max = Math.Max(max, difference);
        }

        return (sum / source.Length, max);
    }

    [Fact]
    public void ACookedBc7TextureSamplesAsThePortableOneDoesAndLikeTheImageItCameFrom()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        RequireBc();
        byte[] portable = Portable();
        byte[] cooked = TextureCooker.Cook("g.wtex", portable, TextureProfile.Desktop);

        TextureData fromPortable = TextureLoader.Load("portable", portable, srgb: false, Caps);
        TextureData fromCooked = TextureLoader.Load("cooked", cooked, srgb: false, Caps);

        Assert.True(fromCooked.IsPacked);
        Assert.Equal((PixelFormat.Bc7UnormBlock, PixelFormat.Bc7UnormBlock), (fromPortable.Format, fromCooked.Format));
        float[] viaPortable = Sample(fromPortable);
        float[] viaCooked = Sample(fromCooked);
        Assert.Equal(viaPortable, viaCooked); // the same blocks: no tolerance
        (double mean, int max) = Error(viaCooked, Gradient());
        Assert.True(max <= MaxChannelError, $"the largest error is {max}/255");
        Assert.True(mean <= MeanChannelError, $"the mean error is {mean}/255");
    }

    [Fact]
    public void EveryLevelOfAnUploadedCookedTextureIsTheBytesOfTheFile()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        RequireBc();
        byte[] cooked = TextureCooker.Cook("g.wtex", Portable(), TextureProfile.Desktop);
        TextureData texture = TextureLoader.Load("cooked", cooked, srgb: false, Caps);
        WtexFile file = WtexFile.Read(cooked);

        using GpuImage image = GpuTextureUpload.Upload(Device, texture);

        for (int level = 0; level < texture.LevelCount; level++)
        {
            // What the device holds is what the file holds, level by level: nothing was shifted by the offsets of the regions.
            Assert.Equal(file.ReadLevel(level).ToArray(), Device.ReadImage(image, ImageState.ShaderRead, (uint)level));
        }
    }

    [Fact]
    public void ATextureOfTheUserInterfaceIsRgba8AndSamplesAsThePortableOneDoes()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        byte[] portable = Portable(WtexGroup.Ui);
        byte[] cooked = TextureCooker.Cook("ui.wtex", portable, TextureProfile.Desktop);

        TextureData fromPortable = TextureLoader.Load("portable", portable, srgb: false, TextureCaps.None);
        TextureData fromCooked = TextureLoader.Load("cooked", cooked, srgb: false, TextureCaps.None);

        Assert.Equal((PixelFormat.R8G8B8A8Unorm, true), (fromCooked.Format, fromCooked.IsPacked));
        Assert.Equal(Sample(fromPortable), Sample(fromCooked));
        (double mean, int max) = Error(Sample(fromCooked), Gradient());
        Assert.True(max <= MaxChannelError && mean <= MeanChannelError, $"{max}, {mean}");
    }

    [Fact]
    public void ATextureWhoseLevelsAreCompressedInTheFileIsUploadedTooAndAnArrayTextureStillIs()
    {
        // Packed from decoded blocks, and from arrays: the same upload path serves both.
        byte[] source = Gradient();
        var info = new WtexInfo { Width = Size, Height = Size, MipCount = 6, Payload = WtexPayload.Rgba8 };
        TextureData mips = new("m", PixelFormat.R8G8B8A8Unorm, Size, Size, ImageDecoder.BuildMipChain(source, Size, Size, srgb: false), false, SamplerData.Default);
        byte[] zstd = WtexFile.Write(info, mips.Mips.Select(m => (ReadOnlyMemory<byte>)m).ToArray(), new WtexWriteOptions { ZstdLevel = 3 });

        TextureData fromFile = TextureLoader.Load("z", zstd, srgb: false, TextureCaps.None);

        Assert.Equal(Sample(mips), Sample(fromFile));
        Assert.Equal(source, fromFile.Mips[0]);
    }

    private static double SrgbToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    [Theory]
    [InlineData(6, 10)]
    [InlineData(13, 7)]
    [InlineData(1, 1)]
    public void ASizeThatIsNotAMultipleOfTheBlockUploadsAndSamplesLikeThePortableOne(int width, int height)
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        RequireBc();
        byte[] portable = Portable(width: width, height: height);
        byte[] cooked = TextureCooker.Cook("odd.wtex", portable, TextureProfile.Desktop);

        TextureData fromPortable = TextureLoader.Load("portable", portable, srgb: false, Caps);
        TextureData fromCooked = TextureLoader.Load("cooked", cooked, srgb: false, Caps);

        Assert.True(fromCooked.IsPacked);
        float[] viaCooked = Sample(fromCooked, width, height);
        Assert.Equal(Sample(fromPortable, width, height), viaCooked);
        if (width > 1)
        {
            // Texels at the edge of a partial block are the texels of the image, within BC7's error (the source is a gradient the block cannot hold exactly everywhere).
            (double mean, int max) = Error(viaCooked, Gradient(width, height));
            Assert.True(max <= 24 && mean <= 6, $"{max}, {mean}");
        }

        using GpuImage image = GpuTextureUpload.Upload(Device, fromCooked);
        WtexFile file = WtexFile.Read(cooked);
        for (int level = 0; level < fromCooked.LevelCount; level++)
        {
            Assert.Equal(file.ReadLevel(level).ToArray(), Device.ReadImage(image, ImageState.ShaderRead, (uint)level));
        }
    }

    [Fact]
    public void ASrgbBc7TextureIsDecodedToLinearLightLikeThePortableOne()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        RequireBc();
        byte[] portable = Portable(width: 6, height: 10, srgb: true);
        byte[] cooked = TextureCooker.Cook("srgb.wtex", portable, TextureProfile.Desktop);

        TextureData fromPortable = TextureLoader.Load("portable", portable, srgb: true, Caps);
        TextureData fromCooked = TextureLoader.Load("cooked", cooked, srgb: true, Caps);

        Assert.Equal((PixelFormat.Bc7SrgbBlock, PixelFormat.Bc7SrgbBlock), (fromPortable.Format, fromCooked.Format));
        float[] viaCooked = Sample(fromCooked, 6, 10);
        Assert.Equal(Sample(fromPortable, 6, 10), viaCooked);
        // The device hands back linear values; the source bytes are sRGB encoded.
        byte[] source = Gradient(6, 10);
        double worst = 0;
        for (int i = 0; i < source.Length; i++)
        {
            double expected = i % 4 == 3 ? source[i] / 255.0 : SrgbToLinear(source[i] / 255.0);
            worst = Math.Max(worst, Math.Abs(viaCooked[i] - expected));
        }

        Assert.True(worst <= 0.06, $"the largest error in linear light is {worst}");
    }

    [Fact]
    public void ABc4MaskIsUploadedAndItsRedChannelIsTheMask()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        RequireBc();
        byte[] cooked = TextureCooker.Cook("mask.wtex", Portable(channels: WtexChannels.R), TextureProfile.Desktop);

        TextureData texture = TextureLoader.Load("mask", cooked, srgb: false, Caps);

        Assert.Equal((PixelFormat.Bc4UnormBlock, true), (texture.Format, texture.IsPacked));
        float[] values = Sample(texture);
        byte[] source = Gradient();
        double worst = 0;
        for (int i = 0; i < Size * Size; i++)
        {
            worst = Math.Max(worst, Math.Abs((values[i * 4] * 255.0) - source[i * 4]));
            Assert.Equal((0f, 1f), (values[(i * 4) + 1], values[(i * 4) + 3])); // BC4 is a red channel: green is 0 and alpha 1
        }

        Assert.True(worst <= MaxChannelError, $"the largest error is {worst}/255");
        using GpuImage image = GpuTextureUpload.Upload(Device, texture);
        WtexFile file = WtexFile.Read(cooked);
        for (int level = 0; level < texture.LevelCount; level++)
        {
            Assert.Equal(file.ReadLevel(level).ToArray(), Device.ReadImage(image, ImageState.ShaderRead, (uint)level));
        }
    }
}
