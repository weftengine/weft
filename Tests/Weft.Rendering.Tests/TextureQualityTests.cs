using System;
using System.IO;
using System.Numerics;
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

/// <summary>Tests for <c>graphics.texture_quality</c> mip skipping and two-channel BC5 normal map upload and decoding.</summary>
public class TextureQualityTests(GpuFixture gpu) : GpuTest(gpu)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public uint Texture;
        public uint Sampler;
        public uint Width;
        public uint Height;
        public ulong Output;
    }

    private const string DecodeNormalShader = """
        #include "common.slang"

        struct Push { uint texture2D; uint sampler; uint width; uint height; float4* output; };
        [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

        [shader("compute")] [numthreads(8, 8, 1)]
        void decodeMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.width || id.y >= push.height)
            {
                return;
            }

            float2 uv = (float2(id.xy) + 0.5) / float2(push.width, push.height);
            float2 encoded = gTextures[push.texture2D].SampleLevel(gSamplers[push.sampler], uv, 0).xy;
            float2 xy = encoded * 2.0 - 1.0;
            float z = sqrt(saturate(1.0 - dot(xy, xy)));
            push.output[id.y * push.width + id.x] = float4(xy, z, 1.0);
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

    private static TextureData MakeTexture(int width, int height, int mips, WtexGroup group = WtexGroup.World, sbyte lodBias = 0)
    {
        byte[][] levels = new byte[mips][];
        for (int i = 0; i < mips; i++)
        {
            int w = Math.Max(1, width >> i);
            int h = Math.Max(1, height >> i);
            levels[i] = new byte[w * h * 4];
        }

        return new TextureData("test", PixelFormat.R8G8B8A8Unorm, width, height, levels, srgb: false, SamplerData.Default)
        {
            Group = group,
            LodBias = lodBias,
        };
    }

    [Fact]
    public void MipsToSkipRespectsQualityGroupLodBiasAndChainBounds()
    {
        TextureData world = MakeTexture(64, 64, 7, WtexGroup.World, lodBias: 0);
        Assert.Equal(0, GpuTextureUpload.MipsToSkip(world, TextureQuality.High));
        Assert.Equal(1, GpuTextureUpload.MipsToSkip(world, TextureQuality.Medium));
        Assert.Equal(2, GpuTextureUpload.MipsToSkip(world, TextureQuality.Low));

        TextureData ui = MakeTexture(64, 64, 7, WtexGroup.Ui, lodBias: 0);
        Assert.Equal(0, GpuTextureUpload.MipsToSkip(ui, TextureQuality.Low));

        TextureData biased = MakeTexture(64, 64, 7, WtexGroup.Character, lodBias: 2);
        Assert.Equal(2, GpuTextureUpload.MipsToSkip(biased, TextureQuality.High));
        Assert.Equal(4, GpuTextureUpload.MipsToSkip(biased, TextureQuality.Low));

        TextureData negativeBias = MakeTexture(64, 64, 7, WtexGroup.World, lodBias: -2);
        Assert.Equal(0, GpuTextureUpload.MipsToSkip(negativeBias, TextureQuality.Medium));

        TextureData singleMip = MakeTexture(16, 16, 1, WtexGroup.World);
        Assert.Equal(0, GpuTextureUpload.MipsToSkip(singleMip, TextureQuality.Low));
    }

    [Fact]
    public void TextureQualityDropsMips()
    {
        Device.TakeValidationErrors();
        TextureData world = MakeTexture(64, 64, 7, WtexGroup.World);
        using GpuImage high = GpuTextureUpload.Upload(Device, world, TextureQuality.High);
        using GpuImage medium = GpuTextureUpload.Upload(Device, world, TextureQuality.Medium);
        using GpuImage low = GpuTextureUpload.Upload(Device, world, TextureQuality.Low);

        Assert.Equal((64u, 64u, 7u), (high.Width, high.Height, high.MipLevels));
        Assert.Equal((32u, 32u, 6u), (medium.Width, medium.Height, medium.MipLevels));
        Assert.Equal((16u, 16u, 5u), (low.Width, low.Height, low.MipLevels));

        TextureData ui = MakeTexture(64, 64, 7, WtexGroup.Ui);
        using GpuImage uiLow = GpuTextureUpload.Upload(Device, ui, TextureQuality.Low);
        Assert.Equal((64u, 64u, 7u), (uiLow.Width, uiLow.Height, uiLow.MipLevels));

        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void TextureQualityDropsMipsOnPackedCookedBc5NormalMap()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        if (!Device.SupportsBc)
        {
            Assert.Skip("GPU does not sample BC formats.");
        }

        Device.TakeValidationErrors();
        byte[] rgba = NormalGridRgba(64, 64);
        var source = new TextureData("n", PixelFormat.R8G8B8A8Unorm, 64, 64, ImageDecoder.BuildMipChain(rgba, 64, 64, srgb: false), srgb: false, SamplerData.Default);
        byte[] portable = WtexFile.FromKtx2(
            "n.wtex",
            BasisEncoder.Encode(source, normalMap: true, normalMapRg: true),
            new WtexSettings { Flags = WtexTraits.NormalMapRG, Group = WtexGroup.World });
        byte[] cooked = TextureCooker.Cook("n.wtex", portable, TextureProfile.Desktop);
        TextureData packed = TextureLoader.Load("n.wtex", cooked, srgb: false, new TextureCaps(Bc: true, Astc: false));

        Assert.True(packed.IsPacked);
        Assert.Equal(PixelFormat.Bc5UnormBlock, packed.Format);

        using GpuImage low = GpuTextureUpload.Upload(Device, packed, TextureQuality.Low);
        Assert.Equal((16u, 16u, 5u), (low.Width, low.Height, low.MipLevels));
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void Bc5NormalMapReconstructsZWithinToleranceOfRgbSource()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        if (!Device.SupportsBc)
        {
            Assert.Skip("GPU does not sample BC formats.");
        }

        const int size = 32;
        Device.TakeValidationErrors();
        byte[] rgba = NormalGridRgba(size, size);
        var source = new TextureData("n-rgb", PixelFormat.R8G8B8A8Unorm, size, size, ImageDecoder.BuildMipChain(rgba, size, size, srgb: false), srgb: false, SamplerData.Default);
        byte[] portable = WtexFile.FromKtx2(
            "n.wtex",
            BasisEncoder.Encode(source, normalMap: true, normalMapRg: true),
            new WtexSettings { Flags = WtexTraits.NormalMapRG, Group = WtexGroup.World });
        TextureData bc5 = TextureLoader.Load("n-bc5", portable, srgb: false, new TextureCaps(Bc: true, Astc: false));
        Assert.Equal(PixelFormat.Bc5UnormBlock, bc5.Format);

        float[] fromRgb = SampleDecodedNormals(source);
        float[] fromBc5 = SampleDecodedNormals(bc5);
        double maxError = 0;
        for (int i = 0; i < fromRgb.Length; i++)
        {
            maxError = Math.Max(maxError, Math.Abs(fromRgb[i] - fromBc5[i]));
        }

        Assert.True(maxError < 0.04, $"BC5 normal reconstruction diverged from RGB source by {maxError:F4}");
        Assert.Empty(Device.TakeValidationErrors());
    }

    private static byte[] NormalGridRgba(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float nx = ((float)x / Math.Max(1, width - 1) - 0.5f) * 1.2f;
                float ny = ((float)y / Math.Max(1, height - 1) - 0.5f) * 1.2f;
                Vector3 n = Vector3.Normalize(new Vector3(nx, ny, 1.0f));
                int i = (y * width + x) * 4;
                rgba[i + 0] = (byte)Math.Clamp((int)Math.Round((n.X * 0.5f + 0.5f) * 255f), 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)Math.Round((n.Y * 0.5f + 0.5f) * 255f), 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)Math.Round((n.Z * 0.5f + 0.5f) * 255f), 0, 255);
                rgba[i + 3] = 255;
            }
        }

        return rgba;
    }

    private float[] SampleDecodedNormals(TextureData texture)
    {
        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderDirectory()] });
        CompiledShader shader = compiler.CompileSource("decode-normal", DecodeNormalShader);
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code("decodeMain"), "decode normals");
        using GpuImage image = GpuTextureUpload.Upload(Device, texture);
        using GpuSampler sampler = Device.CreateSampler(SamplerDescription.NearestClamp, "nearest");
        using GpuBuffer output = Device.CreateBuffer((ulong)(texture.Width * texture.Height * 16), BufferUsage.Storage, MemoryKind.DeviceLocal, "output");
        uint imageSlot = Device.Bindless.AddSampledImage(image);
        uint samplerSlot = Device.Bindless.AddSampler(sampler);
        var push = new Push { Texture = imageSlot, Sampler = samplerSlot, Width = (uint)texture.Width, Height = (uint)texture.Height, Output = output.Address };

        Device.Immediate.Submit(recorder =>
        {
            recorder.Barriers([], [new BufferBarrier(output, BufferState.Undefined, BufferState.ShaderWrite)]);
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(push);
            recorder.Dispatch((uint)((texture.Width + 7) / 8), (uint)((texture.Height + 7) / 8));
            recorder.Barriers([], [new BufferBarrier(output, BufferState.ShaderWrite, BufferState.TransferSource)]);
        });

        Device.Bindless.RemoveSampledImage(imageSlot);
        Device.Bindless.RemoveSampler(samplerSlot);
        byte[] raw = Device.ReadBuffer(output, 0, texture.Width * texture.Height * 16);
        return MemoryMarshal.Cast<byte, float>(raw).ToArray();
    }
}
