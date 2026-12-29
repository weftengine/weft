using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Rendering.Graph;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>CPU tests for <see cref="ColorGradingMath"/> and <see cref="TextureLibrary"/> colour LUT loading.</summary>
public class ColorGradingMathTests
{
    private sealed class CapturingSink : ILogSink
    {
        private readonly Lock _gate = new();
        private readonly List<LogEntry> _entries = [];

        public void Write(in LogEntry entry)
        {
            lock (_gate)
            {
                _entries.Add(entry);
            }
        }

        public List<LogEntry> Matching(string category, string contains)
        {
            lock (_gate)
            {
                return [.. _entries.Where(e => e.Category == category && e.Message.Contains(contains, StringComparison.Ordinal))];
            }
        }
    }

    internal static byte[] BuildLutPixels(int size, Func<Vector3, Vector3> map)
    {
        int width = size * size;
        byte[] rgba = new byte[width * size * 4];
        float scale = 1f / (size - 1);
        for (int b = 0; b < size; b++)
        {
            for (int g = 0; g < size; g++)
            {
                for (int r = 0; r < size; r++)
                {
                    Vector3 mapped = Vector3.Clamp(map(new Vector3(r * scale, g * scale, b * scale)), Vector3.Zero, Vector3.One);
                    int offset = ((g * width) + (b * size) + r) * 4;
                    rgba[offset] = (byte)MathF.Round(mapped.X * 255f);
                    rgba[offset + 1] = (byte)MathF.Round(mapped.Y * 255f);
                    rgba[offset + 2] = (byte)MathF.Round(mapped.Z * 255f);
                    rgba[offset + 3] = 255;
                }
            }
        }

        return rgba;
    }

    [Fact]
    public void WhiteBalanceKeepsNeutralGreyLuminanceAndShiftsInExpectedDirections()
    {
        (Vector3 id0, Vector3 id1, Vector3 id2) = ColorGradingMath.WhiteBalanceMatrix(0f, 0f);
        Assert.Equal(Vector3.UnitX, id0);
        Assert.Equal(Vector3.UnitY, id1);
        Assert.Equal(Vector3.UnitZ, id2);

        var grey = new Vector3(0.5f, 0.5f, 0.5f);
        float greyLuma = Vector3.Dot(grey, ColorGradingMath.Rec709Luma);

        foreach ((float temp, float tint) in new[] { (1f, 0f), (-1f, 0f), (0f, 1f), (0f, -1f), (0.6f, -0.4f), (-0.8f, 0.7f), (1f, -1f), (-1f, 1f) })
        {
            (Vector3 r0, Vector3 r1, Vector3 r2) = ColorGradingMath.WhiteBalanceMatrix(temp, tint);
            var balanced = new Vector3(Vector3.Dot(r0, grey), Vector3.Dot(r1, grey), Vector3.Dot(r2, grey));
            float luma = Vector3.Dot(balanced, ColorGradingMath.Rec709Luma);
            Assert.InRange(MathF.Abs(luma - greyLuma), 0f, 1e-5f);
        }

        Vector3 Apply(float temp, float tint)
        {
            (Vector3 r0, Vector3 r1, Vector3 r2) = ColorGradingMath.WhiteBalanceMatrix(temp, tint);
            return new Vector3(Vector3.Dot(r0, grey), Vector3.Dot(r1, grey), Vector3.Dot(r2, grey));
        }

        Vector3 warm = Apply(0.8f, 0f);
        Assert.True(warm.X > warm.Z, $"positive temperature should warm (R > B), got {warm}");

        Vector3 cool = Apply(-0.8f, 0f);
        Assert.True(cool.Z > cool.X, $"negative temperature should cool (B > R), got {cool}");

        Vector3 magenta = Apply(0f, 0.8f);
        Assert.True(magenta.Y < magenta.X && magenta.Y < magenta.Z, $"positive tint should shift towards magenta (G < R, B), got {magenta}");

        Vector3 green = Apply(0f, -0.8f);
        Assert.True(green.Y > green.X && green.Y > green.Z, $"negative tint should shift towards green (G > R, B), got {green}");
    }

    [Fact]
    public void ContrastLiftGammaGainAndSaturationFollowTheSpecification()
    {
        var contrastSettings = new RenderSettings { Contrast = 0.6f };
        uint flags = ColorGradingMath.Prepare(contrastSettings, 0, 0, 0, out GpuTonemapGrading grading);
        Assert.Equal(GpuTonemapGradingFlags.Contrast, flags);
        Vector3 pivot = ColorGradingMath.ApplyLinear(new Vector3(0.18f), new Vector2(0.5f), flags, in grading);
        Assert.Equal(0.18f, pivot.X, 1e-5f);

        Vector3 bright = ColorGradingMath.ApplyLinear(new Vector3(0.5f), new Vector2(0.5f), flags, in grading);
        Assert.Equal(MathF.Pow(0.5f / 0.18f, 1.6f) * 0.18f, bright.X, 1e-5f);

        // Lift, gain and gamma: c = max(c * (1 + Gain) + 0.18 * Lift, 0), then pow(c, 1 / max(1 + Gamma, 0.1)).
        var lgg = new RenderSettings
        {
            Lift = new Vector3(0.1f, -0.2f, 0.0f),
            Gain = new Vector3(0.25f, 0.0f, -0.5f),
            Gamma = new Vector3(0.5f, -0.5f, -1.0f),
        };
        uint lggFlags = ColorGradingMath.Prepare(lgg, 0, 0, 0, out GpuTonemapGrading lggGrading);
        var input = new Vector3(0.4f, 0.3f, 0.2f);
        Vector3 lggOut = ColorGradingMath.ApplyLinear(input, new Vector2(0.5f), lggFlags, in lggGrading);
        Assert.Equal(MathF.Pow((0.4f * 1.25f) + (0.18f * 0.1f), 1f / 1.5f), lggOut.X, 1e-5f);
        Assert.Equal(MathF.Pow((0.3f * 1.0f) + (0.18f * -0.2f), 1f / 0.5f), lggOut.Y, 1e-5f);
        Assert.Equal(MathF.Pow(0.2f * 0.5f, 1f / 0.1f), lggOut.Z, 1e-5f);

        // Saturation -1 gives exact Rec.709 luminance grey.
        var desat = new RenderSettings { Saturation = -1f };
        uint satFlags = ColorGradingMath.Prepare(desat, 0, 0, 0, out GpuTonemapGrading satGrading);
        var colour = new Vector3(0.9f, 0.2f, 0.4f);
        Vector3 grey = ColorGradingMath.ApplyLinear(colour, new Vector2(0.5f), satFlags, in satGrading);
        float expectedLuma = Vector3.Dot(colour, ColorGradingMath.Rec709Luma);
        Assert.Equal(expectedLuma, grey.X, 1e-6f);
        Assert.Equal(expectedLuma, grey.Y, 1e-6f);
        Assert.Equal(expectedLuma, grey.Z, 1e-6f);
    }

    [Fact]
    public void NonFiniteAndOutOfRangeValuesAreRefusedAndClamped()
    {
        var nonFinite = new RenderSettings
        {
            Temperature = float.NaN,
            Tint = float.PositiveInfinity,
            Contrast = float.NegativeInfinity,
            Lift = new Vector3(float.NaN, float.PositiveInfinity, float.NegativeInfinity),
            Gamma = new Vector3(float.NaN),
            Gain = new Vector3(float.PositiveInfinity),
            Saturation = float.NaN,
            Vignette = float.NaN,
            VignetteSoftness = float.NaN,
            LutFade = float.NaN,
            Grain = float.PositiveInfinity,
        };
        Assert.Equal(0u, ColorGradingMath.Prepare(nonFinite, 0, 0, 0, out _));

        var extreme = new RenderSettings
        {
            Temperature = 5f,
            Contrast = -5f,
            Gamma = new Vector3(-5f, 5f, 0f),
            Vignette = 3f,
            VignetteSoftness = 0f,
            Grain = 2f,
        };
        uint flags = ColorGradingMath.Prepare(extreme, 0, 0, 0, out GpuTonemapGrading grading);
        Assert.NotEqual(0u, flags);
        Assert.Equal(ColorGradingMath.MinContrastExponent, grading.WhiteBalance0.W, 1e-6f);
        Assert.Equal(1f / ColorGradingMath.MinGammaDenominator, grading.InvGamma.X, 1e-5f);
        Assert.Equal(0.5f, grading.InvGamma.Y, 1e-5f);
        Assert.Equal(1f, grading.WhiteBalance2.W, 1e-6f);
        Assert.Equal(0.5f, grading.Lift.W, 1e-6f);
        Assert.Equal(1f, grading.InvGamma.W, 1e-6f);
    }

    [Fact]
    public void WrongShapeLutIsLoggedOnceWithPathAndSizeAndValidStripsLoad()
    {
        string folder = Directory.CreateTempSubdirectory("weft-lut-test").FullName;
        var sink = new CapturingSink();
        Log.AddSink(sink);
        try
        {
            byte[] wrongPixels = new byte[64 * 64 * 4];
            File.WriteAllBytes(Path.Combine(folder, "bad_lut.png"), Png.Encode(64, 64, wrongPixels));

            byte[] lut16Pixels = BuildLutPixels(16, static c => c);
            File.WriteAllBytes(Path.Combine(folder, "identity_16.png"), Png.Encode(256, 16, lut16Pixels));

            byte[] lut32Pixels = BuildLutPixels(32, static c => new Vector3(c.Z, c.Y, c.X));
            File.WriteAllBytes(Path.Combine(folder, "swap_32.png"), Png.Encode(1024, 32, lut32Pixels));
            File.WriteAllText(Path.Combine(folder, "swap_32.png.wimp"), "<Import srgb=\"false\" mips=\"false\" compression=\"none\" maxSize=\"none\"/>");

            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(folder, writable: true));
            var content = new ContentLoader(files);
            using var textures = new TextureLibrary(files, content);

            uint badId = textures.Load("res://bad_lut.png");
            Assert.Null(textures.FindLut(badId));
            Assert.Null(textures.FindLut(badId));

            List<LogEntry> errors = sink.Matching("Textures", "bad_lut.png");
            Assert.Single(errors);
            Assert.Equal(LogLevel.Error, errors[0].Level);
            Assert.Contains("64x64", errors[0].Message, StringComparison.Ordinal);

            uint id16 = textures.Load("res://identity_16.png");
            ColorLutData? lut16 = textures.FindLut(id16);
            Assert.NotNull(lut16);
            Assert.Equal(16, lut16.Size);
            Assert.Equal(256, lut16.Width);
            Assert.Equal(16, lut16.Height);
            Assert.Equal(lut16Pixels, lut16.Pixels.ToArray());

            // Imported .wtex with compression="none" srgb="false" mips="false" maxSize="none" keeps exact bytes.
            Assert.True(new AssetImporter(files).Run().Success);
            content.Refresh();
            uint id32 = textures.Load("res://swap_32.png");
            ColorLutData? lut32 = textures.FindLut(id32);
            Assert.NotNull(lut32);
            Assert.Equal(32, lut32.Size);
            Assert.Equal(lut32Pixels, lut32.Pixels.ToArray());
        }
        finally
        {
            Log.RemoveSink(sink);
            Directory.Delete(folder, recursive: true);
        }
    }
}

/// <summary>GPU tests for colour grading, LUT, vignette and film grain in <c>tonemap.slang</c>.</summary>
public class ColorGradingGpuTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint GradientWidth = 128;
    private const uint GradientHeight = 16;

    private static readonly Vector3[] s_rows =
    [
        new(1f, 1f, 1f),
        new(1f, 0f, 0f),
        new(0f, 1f, 0f),
        new(0f, 0f, 1f),
        new(1f, 0.5f, 0.1f),
        new(0.1f, 0.6f, 1f),
        new(1f, 0.9f, 0f),
        new(0.5f, 0.5f, 0.5f),
    ];

    private static Vector3[] MakeGradient(uint width, uint height)
    {
        var input = new Vector3[width * height];
        for (uint y = 0; y < height; y++)
        {
            Vector3 rowColor = s_rows[y % (uint)s_rows.Length];
            for (uint x = 0; x < width; x++)
            {
                float scale = 0.005f * MathF.Pow(10f / 0.005f, x / (float)(width - 1));
                input[(y * width) + x] = rowColor * scale;
            }
        }

        return input;
    }

    private static Vector3[] MakeUniform(uint width, uint height, Vector3 color)
    {
        var input = new Vector3[width * height];
        Array.Fill(input, color);
        return input;
    }

    private unsafe byte[] RunTonemap(Vector3[] colors, uint width, uint height, RenderSettings settings, out Vector3[] halfInput, uint frameIndex = 0)
    {
        halfInput = new Vector3[colors.Length];
        byte[] texels = new byte[colors.Length * 8];
        for (int i = 0; i < colors.Length; i++)
        {
            var h0 = (Half)colors[i].X;
            var h1 = (Half)colors[i].Y;
            var h2 = (Half)colors[i].Z;
            var h3 = (Half)1f;
            halfInput[i] = new Vector3((float)h0, (float)h1, (float)h2);
            BitConverter.TryWriteBytes(texels.AsSpan((i * 8) + 0), h0);
            BitConverter.TryWriteBytes(texels.AsSpan((i * 8) + 2), h1);
            BitConverter.TryWriteBytes(texels.AsSpan((i * 8) + 4), h2);
            BitConverter.TryWriteBytes(texels.AsSpan((i * 8) + 6), h3);
        }

        using GpuImage hdr = Device.CreateImage(new ImageDescription(PixelFormat.R16G16B16A16Sfloat, width, height, ImageUsage.Sampled), "grading HDR input");
        Device.UploadImage(hdr, texels, [new ImageRegion(0, 0, 0, width, height)], ImageState.ShaderRead);
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.ColorAttachment), "grading output");
        using GpuSampler nearest = Device.CreateSampler(SamplerDescription.NearestClamp, "grading HDR sampler");
        using GpuSampler linear = Device.CreateSampler(SamplerDescription.LinearClamp, "grading LUT sampler");
        uint hdrIndex = Device.Bindless.AddSampledImage(hdr);
        uint nearestIndex = Device.Bindless.AddSampler(nearest);
        uint linearIndex = Device.Bindless.AddSampler(linear);

        GpuImage? lutImage = null;
        uint lutIndex = 0;
        if (settings.Lut is { } lut)
        {
            lutImage = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, (uint)lut.Width, (uint)lut.Height, ImageUsage.Sampled, MipLevels: 1), "grading LUT");
            Device.UploadImage(lutImage, lut.Pixels.Span, [new ImageRegion(0, 0, 0, (uint)lut.Width, (uint)lut.Height)], ImageState.ShaderRead);
            lutIndex = Device.Bindless.AddSampledImage(lutImage);
        }

        try
        {
            CompiledShader shader = ShaderFiles.Compile(Device, "tonemap.slang");
            using Pipeline pipeline = Device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(shader.Code("fullscreenVs"), shader.Code("tonemapFs"), [PixelFormat.R8G8B8A8Unorm], CullMode: CullMode.None), "grading tonemap");
            using var pool = new TransientPool(Device);
            using var loop = Device.CreateFrameLoop();

            uint gradeFlags = ColorGradingMath.Prepare(settings, lutIndex, linearIndex, frameIndex, out GpuTonemapGrading grading);

            Frame frame = loop.BeginFrame()!;
            ulong gradingAddress = 0;
            if (gradeFlags != 0)
            {
                FrameAllocation alloc = frame.Allocate(sizeof(GpuTonemapGrading), 16);
                *(GpuTonemapGrading*)alloc.Memory = grading;
                gradingAddress = alloc.Address;
            }

            var graph = new RenderGraph(Device, pool);
            ImageHandle source = graph.ImportImage("HDR", hdr, ImageState.ShaderRead, ImageState.ShaderRead, sampledIndex: hdrIndex);
            ImageHandle output = graph.ImportImage("Output", target, ImageState.Undefined, ImageState.TransferSource, output: true);
            graph.AddPass("Tonemap", PassType.Graphics, pass =>
            {
                pass.ReadSampled(source);
                pass.WriteColor(output, Vector4.Zero);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(pipeline);
                    context.Recorder.PushConstants(new GpuTonemapPush
                    {
                        Texture = hdrIndex,
                        Sampler = nearestIndex,
                        Tonemapper = (uint)settings.Tonemapper,
                        GradeFlags = gradeFlags,
                        Grading = gradingAddress,
                    });
                    context.Recorder.Draw(3);
                });
            });
            graph.Execute(frame);
            loop.EndFrame(frame);
            loop.WaitIdle();

            return Device.ReadImage(target, ImageState.TransferSource);
        }
        finally
        {
            if (lutImage is not null)
            {
                Device.Bindless.RemoveSampledImage(lutIndex);
                lutImage.Dispose();
            }

            Device.Bindless.RemoveSampler(linearIndex);
            Device.Bindless.RemoveSampler(nearestIndex);
            Device.Bindless.RemoveSampledImage(hdrIndex);
        }
    }

    [Fact]
    public void AllZeroGradingProducesTheExactSameImageBitForBit()
    {
        Vector3[] colors = MakeGradient(GradientWidth, GradientHeight);
        byte[] baseline = RunTonemap(colors, GradientWidth, GradientHeight, new RenderSettings { Tonemapper = Tonemapper.Gt7 }, out _);
        byte[] zeroed = RunTonemap(colors, GradientWidth, GradientHeight, new RenderSettings
        {
            Tonemapper = Tonemapper.Gt7,
            Temperature = 0f,
            Tint = 0f,
            Contrast = 0f,
            Lift = Vector3.Zero,
            Gamma = Vector3.Zero,
            Gain = Vector3.Zero,
            Saturation = 0f,
            Vignette = 0f,
            VignetteSoftness = 0f,
            Lut = null,
            LutFade = 0f,
            Grain = 0f,
        }, out _);

        Assert.Equal(baseline, zeroed);
    }

    [Theory]
    [InlineData(Tonemapper.Gt7)]
    [InlineData(Tonemapper.PbrNeutral)]
    public void TheShaderMatchesTheCpuTwinWithAllGradingStagesActive(Tonemapper tonemapper)
    {
        Vector3[] colors = MakeGradient(GradientWidth, GradientHeight);
        var lut = new ColorLutData("Warm curve", 32, ColorGradingMathTests.BuildLutPixels(32, static c => new Vector3(
            MathF.Pow(c.X, 0.9f),
            MathF.Pow(c.Y, 1.05f),
            MathF.Pow(c.Z, 1.15f))));

        var settings = new RenderSettings
        {
            Tonemapper = tonemapper,
            Temperature = 0.35f,
            Tint = -0.25f,
            Contrast = 0.2f,
            Lift = new Vector3(0.05f, -0.03f, 0.02f),
            Gamma = new Vector3(0.15f, -0.1f, 0.05f),
            Gain = new Vector3(0.1f, 0.05f, -0.1f),
            Saturation = 0.25f,
            Vignette = 0.6f,
            VignetteSoftness = 0.45f,
            Lut = lut,
            LutFade = 0.2f,
            Grain = 0.35f,
        };

        const uint frameIndex = 7;
        byte[] gpu = RunTonemap(colors, GradientWidth, GradientHeight, settings, out Vector3[] halfInput, frameIndex);

        for (uint y = 0; y < GradientHeight; y++)
        {
            for (uint x = 0; x < GradientWidth; x++)
            {
                int i = (int)((y * GradientWidth) + x);
                var uv = new Vector2((x + 0.5f) / GradientWidth, (y + 0.5f) / GradientHeight);
                Vector3 expected = ColorGradingMath.ToDisplay(halfInput[i], uv, x, y, settings, frameIndex) * 255f;
                float[] want = [expected.X, expected.Y, expected.Z];
                for (int c = 0; c < 3; c++)
                {
                    float diff = MathF.Abs(want[c] - gpu[(i * 4) + c]);
                    Assert.True(diff <= 2.5f, $"{tonemapper} pixel {x},{y}: channel {c} expected {want[c]:F2}, got {gpu[(i * 4) + c]}");
                }
            }
        }
    }

    [Fact]
    public void SaturationMinusOneProducesGrey()
    {
        Vector3[] colors = MakeGradient(GradientWidth, GradientHeight);
        byte[] pixels = RunTonemap(colors, GradientWidth, GradientHeight, new RenderSettings { Tonemapper = Tonemapper.Gt7, Saturation = -1f }, out _);

        int nonZero = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte r = pixels[i];
            byte g = pixels[i + 1];
            byte b = pixels[i + 2];
            Assert.True(Math.Abs(r - g) <= 1 && Math.Abs(g - b) <= 1 && Math.Abs(r - b) <= 1, $"pixel {i / 4} not grey: ({r}, {g}, {b})");
            if (r > 20)
            {
                nonZero++;
            }
        }

        Assert.True(nonZero > 100, "desaturated image should not be black");
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void IdentityLutChangesNothingBeyondEightBitRounding(int size)
    {
        Vector3[] colors = MakeGradient(GradientWidth, GradientHeight);
        var baseSettings = new RenderSettings { Tonemapper = Tonemapper.Gt7 };
        byte[] baseline = RunTonemap(colors, GradientWidth, GradientHeight, baseSettings, out _);

        var identity = new ColorLutData($"Identity {size}", size, ColorGradingMathTests.BuildLutPixels(size, static c => c));
        byte[] withLut = RunTonemap(colors, GradientWidth, GradientHeight, new RenderSettings { Tonemapper = Tonemapper.Gt7, Lut = identity, LutFade = 0f }, out _);

        for (int i = 0; i < baseline.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                int diff = Math.Abs(baseline[i + c] - withLut[i + c]);
                Assert.True(diff <= 1, $"size-{size} identity LUT pixel {i / 4} channel {c}: baseline {baseline[i + c]}, with LUT {withLut[i + c]}");
            }
        }
    }

    [Fact]
    public void RedBlueSwapLutSwapsRedAndBlueAndFadeRestoresOriginal()
    {
        Vector3[] colors = MakeGradient(GradientWidth, GradientHeight);
        byte[] baseline = RunTonemap(colors, GradientWidth, GradientHeight, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral }, out _);

        var swap = new ColorLutData("RB swap", 32, ColorGradingMathTests.BuildLutPixels(32, static c => new Vector3(c.Z, c.Y, c.X)));
        byte[] swapped = RunTonemap(colors, GradientWidth, GradientHeight, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, Lut = swap, LutFade = 0f }, out _);

        int changed = 0;
        for (int i = 0; i < baseline.Length; i += 4)
        {
            Assert.True(Math.Abs(swapped[i + 0] - baseline[i + 2]) <= 1, $"pixel {i / 4} R expected {baseline[i + 2]}, got {swapped[i + 0]}");
            Assert.True(Math.Abs(swapped[i + 1] - baseline[i + 1]) <= 1, $"pixel {i / 4} G expected {baseline[i + 1]}, got {swapped[i + 1]}");
            Assert.True(Math.Abs(swapped[i + 2] - baseline[i + 0]) <= 1, $"pixel {i / 4} B expected {baseline[i + 0]}, got {swapped[i + 2]}");
            if (Math.Abs(swapped[i + 0] - baseline[i + 0]) > 40)
            {
                changed++;
            }
        }

        Assert.True(changed > 100, "red/blue swap LUT should noticeably change saturated pixels");

        byte[] fadedOut = RunTonemap(colors, GradientWidth, GradientHeight, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, Lut = swap, LutFade = 1f }, out _);
        Assert.Equal(baseline, fadedOut);
    }

    [Fact]
    public void VignetteDarkensCornersAndNotTheCentre()
    {
        const uint width = 128;
        const uint height = 64;
        Vector3[] uniform = MakeUniform(width, height, new Vector3(0.5f, 0.5f, 0.5f));
        byte[] plain = RunTonemap(uniform, width, height, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral }, out _);
        byte[] vignetted = RunTonemap(uniform, width, height, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, Vignette = 1f, VignetteSoftness = 0.5f }, out _);

        static byte Red(byte[] pixels, uint w, uint x, uint y) => pixels[((y * w) + x) * 4];

        byte plainCentre = Red(plain, width, width / 2, height / 2);
        byte vigCentre = Red(vignetted, width, width / 2, height / 2);
        Assert.Equal(plainCentre, vigCentre);

        // All four corners are near black when Vignette = 1.
        foreach ((uint cx, uint cy) in new[] { (0u, 0u), (width - 1, 0u), (0u, height - 1), (width - 1, height - 1) })
        {
            byte corner = Red(vignetted, width, cx, cy);
            Assert.True(corner <= 5, $"corner ({cx},{cy}) should be near black, got {corner}");
        }

        // Mid-edges along both axes follow the picture's aspect ratio equally (elliptical, not circular).
        byte leftMid = Red(vignetted, width, 0, height / 2);
        byte topMid = Red(vignetted, width, width / 2, 0);
        Assert.True(leftMid < vigCentre - 20, $"left edge should darken ({leftMid} vs centre {vigCentre})");
        Assert.True(Math.Abs(leftMid - topMid) <= 4, $"vignette should follow picture aspect ratio (left edge {leftMid}, top edge {topMid})");
    }

    [Fact]
    public void GrainKeepsAverageBrightnessDiffersBetweenFramesAndIsWeakerInHighlights()
    {
        const uint width = 128;
        const uint height = 128;
        Vector3[] midGrey = MakeUniform(width, height, new Vector3(0.22f, 0.22f, 0.22f));
        byte[] plain = RunTonemap(midGrey, width, height, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral }, out _);
        byte[] frame0 = RunTonemap(midGrey, width, height, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, Grain = 0.6f }, out _, frameIndex: 0);
        byte[] frame1 = RunTonemap(midGrey, width, height, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, Grain = 0.6f }, out _, frameIndex: 1);

        static (double Mean, double StdDev) Stats(byte[] pixels)
        {
            int count = pixels.Length / 4;
            double sum = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                sum += pixels[i];
            }

            double mean = sum / count;
            double sq = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                double d = pixels[i] - mean;
                sq += d * d;
            }

            return (mean, Math.Sqrt(sq / count));
        }

        (double plainMean, _) = Stats(plain);
        (double mean0, double std0) = Stats(frame0);
        (double mean1, double std1) = Stats(frame1);

        Assert.InRange(Math.Abs(mean0 - plainMean), 0.0, 1.0);
        Assert.InRange(Math.Abs(mean1 - plainMean), 0.0, 1.0);
        Assert.True(std0 > 2.0 && std1 > 2.0, $"expected visible grain variance (std0={std0:F2}, std1={std1:F2})");

        int differing = 0;
        for (int i = 0; i < frame0.Length; i += 4)
        {
            if (frame0[i] != frame1[i])
            {
                differing++;
            }
        }

        Assert.True(differing > (int)(width * height * 0.8), $"consecutive frames should differ across most pixels ({differing}/{width * height})");

        // Bright pixels get weaker grain than midtones.
        Vector3[] bright = MakeUniform(width, height, new Vector3(4.0f, 4.0f, 4.0f));
        byte[] brightGrained = RunTonemap(bright, width, height, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, Grain = 0.6f }, out _, frameIndex: 0);
        (_, double brightStd) = Stats(brightGrained);
        Assert.True(brightStd < std0 * 0.5, $"grain should be weaker in highlights (bright std {brightStd:F2} vs midtone std {std0:F2})");
    }

    [Fact]
    public void SceneRendererAppliesPostProcessGradingAndLutAndIgnoresWrongShapeOrNaN()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        const uint width = 96;
        const uint height = 64;
        string folder = Directory.CreateTempSubdirectory("weft-grading-scene").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "swap.png"), Png.Encode(1024, 32, ColorGradingMathTests.BuildLutPixels(32, static c => new Vector3(c.Z, c.Y, c.X))));
            File.WriteAllBytes(Path.Combine(folder, "wrong.png"), Png.Encode(32, 32, new byte[32 * 32 * 4]));

            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(folder));
            var content = new ContentLoader(files);

            using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            using var models = new ModelLibrary(files, content);
            using var textures = new TextureLibrary(files, content);
            models.Attach(renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
            using var ecs = new World();
            using var view = new RenderWorld(ecs, models, textures: textures) { WaitForModels = true };
            using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.ColorAttachment), "Scene grading target");
            using FrameLoop loop = Device.CreateFrameLoop();

            var sceneModel = new TestScene();
            int redMat = sceneModel.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.9f, 0.1f, 0.1f, 1f), Unlit = true });
            sceneModel.AddWall(Vector3.Zero, 10f, 10f, redMat);
            Entity wall = ecs.CreateEntity("wall");
            ecs.Set(wall, Transform.Identity);
            ecs.Set(wall, new ModelRenderer { Model = models.Add(sceneModel.ToModel()) });
            Entity post = ecs.CreateEntity("post");
            var camera = new Camera { Position = new Double3(0, 0, 3) };
            camera.LookAt(Double3.Zero);

            byte[] Draw(PostProcess component)
            {
                ecs.Set(post, component);
                ecs.Progress(1f / 60f);
                var settings = new RenderSettings { ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100, Tonemapper = Tonemapper.PbrNeutral };
                Assert.True(view.ApplyPostProcess(settings));
                settings.ExposureMode = ExposureMode.Fixed;
                settings.Ev100 = Legacy.Ev100;
                settings.Tonemapper = Tonemapper.PbrNeutral;
                Frame frame = loop.BeginFrame()!;
                renderer.Render(frame, view, camera, RenderTarget.Offscreen(target), settings);
                loop.EndFrame(frame);
                loop.WaitIdle();
                return Device.ReadImage(target, ImageState.TransferSource);
            }

            byte[] plain = Draw(new PostProcess());
            int mid = (((int)height / 2) * (int)width + ((int)width / 2)) * 4;
            Assert.True(plain[mid + 0] > 180 && plain[mid + 2] < 100, $"expected red wall, got ({plain[mid]}, {plain[mid + 1]}, {plain[mid + 2]})");

            // Red/blue swap LUT turns the red wall blue.
            uint swapId = textures.Load("res://swap.png");
            byte[] swapped = Draw(new PostProcess { Lut = swapId });
            Assert.True(swapped[mid + 2] > 180 && swapped[mid + 0] < 100, $"expected blue wall after RB swap LUT, got ({swapped[mid]}, {swapped[mid + 1]}, {swapped[mid + 2]})");

            // Wrong-shape LUT is ignored and gives the plain picture back.
            uint wrongId = textures.Load("res://wrong.png");
            byte[] ignored = Draw(new PostProcess { Lut = wrongId });
            Assert.Equal(plain, ignored);

            // Two consecutive frames with film grain differ through SceneRenderer's own frame counter.
            byte[] grainFrame0 = Draw(new PostProcess { Grain = 0.6f });
            byte[] grainFrame1 = Draw(new PostProcess { Grain = 0.6f });
            Assert.NotEqual(grainFrame0, grainFrame1);

            // Non-finite values are refused and produce the exact plain picture (no blackouts).
            byte[] nanRefused = Draw(new PostProcess
            {
                Temperature = float.NaN,
                Tint = float.PositiveInfinity,
                Contrast = float.NaN,
                Lift = new Vector3(float.NaN),
                Gamma = new Vector3(float.NegativeInfinity),
                Gain = new Vector3(float.NaN),
                Saturation = float.PositiveInfinity,
                Vignette = float.NaN,
                VignetteSoftness = float.NaN,
                LutFade = float.NaN,
                Grain = float.NaN,
            });
            Assert.Equal(plain, nanRefused);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
