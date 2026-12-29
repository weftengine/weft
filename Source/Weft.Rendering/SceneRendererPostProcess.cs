using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The screen-space passes' share of <see cref="SceneRenderer"/>: the ambient occlusion (GTAO, or traced with rays) the forward pass reads, and what comes after it: TAA, the auto-exposure, bloom, the debug draw and the tone
/// mapping into the target.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private readonly ReloadablePipelines<TonemapPipelines> _tonemap;
    private readonly ReloadablePipelines<ExposurePipelines> _exposure;
    private readonly ReloadablePipelines<GtaoPipelines> _gtao;
    private readonly ReloadablePipelines<TaaPipelines> _taa;
    private readonly ReloadablePipelines<BloomPipelines> _bloom;
    private readonly ReloadablePipelines<DebugPipelines> _debugPipelines;
    private readonly DebugDrawRenderer _debugDraw;
    private readonly HashSet<PixelFormat> _targetFormats = [];

    private readonly TaaHistoryBuffer?[] _taaHistory = new TaaHistoryBuffer?[2];
    private uint _taaWidth;
    private uint _taaHeight;
    private int _taaWriteIndex;
    private bool _taaHistoryValid;
    private int _taaFrameIndex;
    private Double3 _prevCameraPosition;
    private Matrix4x4 _prevUnjitteredViewProj = Matrix4x4.Identity;

    // The auto-exposure's state lives on the GPU between frames: the adapted exposure (read by the next frame's forward pass) and the luminance histogram (cleared by the pass that reads it).
    private readonly GpuBuffer _exposureState;
    private readonly GpuBuffer _histogram;
    private bool _exposureValid;
    private long _lastExposureTicks;

    // The colour LUT currently uploaded to the GPU; replaced and deferred on the frame whenever RenderSettings.Lut changes.
    private ColorLutData? _lutData;
    private GpuImage? _lutImage;
    private uint _lutIndex;
    private uint _gradeFrameIndex;

    private sealed class RetiredLut(GraphicsDevice device, GpuImage image, uint index) : IDisposable
    {
        public void Dispose()
        {
            device.Bindless.RemoveSampledImage(index);
            image.Dispose();
        }
    }

    /// <summary>The auto-exposure's two compute passes: the luminance histogram of the HDR image, and the exposure it leads to.</summary>
    private sealed record ExposurePipelines(Pipeline Histogram, Pipeline Resolve);

    private sealed record GtaoPipelines(Pipeline Compute, Pipeline Denoise);

    private sealed record TaaPipelines(Pipeline Resolve);

    private sealed record BloomPipelines(Pipeline Downsample, Pipeline Upsample);

    /// <summary>The debug lines (depth-tested, and a faint pass without the test for what is hidden) and triangles.</summary>
    private sealed record DebugPipelines(Pipeline Lines, Pipeline HiddenLines, Pipeline Triangles, Pipeline Bounds);

    /// <summary>
    /// What a frame does about its exposure: the scene's luminance (cd/m2) is multiplied by it in the forward pass. With auto-exposure it is the one the previous frame's histogram led to (<see cref="UseAdapted"/>: so no
    /// frame waits for the GPU); the first frame, and the one after a switch from another mode, uses the manual EV100 and then starts the adaptation (<see cref="Reset"/>) at the exposure the histogram calls for.
    /// </summary>
    private readonly record struct ExposurePlan(bool Auto, bool UseAdapted, bool Reset, float Compensation, float DeltaTime);

    /// <summary>The images TAA leaves: what the passes after it read (<see cref="Post"/>), what is tone mapped (<see cref="Tonemap"/>: a copy when the debug draw draws over it), and the history it wrote.</summary>
    private readonly record struct TaaResult(ImageHandle Post, ImageHandle Tonemap, TaaHistoryBuffer? Written);

    private sealed class TaaHistoryBuffer : IDisposable
    {
        private readonly GraphicsDevice _device;

        public TaaHistoryBuffer(GraphicsDevice device, uint width, uint height, string name)
        {
            _device = device;
            Image = device.CreateImage(new ImageDescription(PixelFormat.R16G16B16A16Sfloat, width, height, ImageUsage.Sampled | ImageUsage.Storage), name);
            SampledIndex = device.Bindless.AddSampledImage(Image);
            StorageIndex = device.Bindless.AddStorageImage(Image.View);
        }

        public GpuImage Image { get; }

        public uint SampledIndex { get; }

        public uint StorageIndex { get; }

        public ImageState State { get; set; } = ImageState.Undefined;

        public void Dispose()
        {
            _device.Bindless.RemoveStorageImage(StorageIndex);
            _device.Bindless.RemoveSampledImage(SampledIndex);
            Image.Dispose();
        }
    }

    /// <summary>The tone mapper: one pipeline per target format, made when the format is first rendered to (a rebuild makes them again for the formats seen).</summary>
    private sealed class TonemapPipelines(GraphicsDevice device, PipelineScope scope, ShaderCode fullscreen, ShaderCode fragment)
    {
        private readonly Dictionary<PixelFormat, Pipeline> _pipelines = [];

        public Pipeline For(PixelFormat format)
        {
            if (!_pipelines.TryGetValue(format, out Pipeline? pipeline))
            {
                pipeline = scope.Add(device.CreateGraphicsPipeline(new GraphicsPipelineDescription(fullscreen, fragment, [format], CullMode: CullMode.None), $"Tonemap {format}"));
                _pipelines[format] = pipeline;
            }

            return pipeline;
        }
    }

    /// <summary>The auto-exposure's state as the GPU left it: the exposure factor (without compensation), the adapted EV100 and the scene's average luminance in cd/m2. For tests; the renderer itself never reads it back.</summary>
    internal (float Scale, float Ev100, float AverageLuminance) ReadExposureState()
    {
        byte[] bytes = _device.ReadBuffer(_exposureState, 0, 4 * sizeof(float));
        return (BitConverter.ToSingle(bytes, 0), BitConverter.ToSingle(bytes, 4), BitConverter.ToSingle(bytes, 8));
    }

    /// <summary>Without TAA the history is not valid any more; at a new size it goes (deferred until the GPU is done with it), and the next TAA frame starts a new one.</summary>
    private void PrepareTaaHistory(Frame frame, bool enableTaa, uint width, uint height)
    {
        if (!enableTaa)
        {
            _taaHistoryValid = false;
        }
        else if (_taaWidth != width || _taaHeight != height)
        {
            for (int i = 0; i < 2; i++)
            {
                if (_taaHistory[i] is { } oldHistory)
                {
                    frame.Defer(oldHistory);
                    _taaHistory[i] = null;
                }
            }

            _taaWidth = width;
            _taaHeight = height;
            _taaWriteIndex = 0;
            _taaHistoryValid = false;
        }
    }

    /// <summary>What the frame does about its exposure (see <see cref="ExposurePlan"/>); a frame with auto-exposure makes the next one use what it adapts to.</summary>
    private ExposurePlan PlanExposure(RenderSettings settings)
    {
        bool auto = settings.ExposureMode == ExposureMode.Auto;
        var plan = new ExposurePlan(
            auto,
            auto && _exposureValid,
            auto && !_exposureValid,
            MathF.Max(settings.Exposure, 1e-4f) * MathF.Max(settings.DevExposure, 1e-4f),
            settings.DeltaTime ?? MeasureDeltaTime(auto));
        _exposureValid = auto;
        return plan;
    }

    /// <summary>The seconds since the previous frame that adapted the exposure (0.25 at most, so a stall does not make the exposure jump), for the adaptation of auto-exposure.</summary>
    private float MeasureDeltaTime(bool autoExposure)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float seconds = _lastExposureTicks == 0 || !_exposureValid ? 1f / 60f : (float)System.Diagnostics.Stopwatch.GetElapsedTime(_lastExposureTicks, now).TotalSeconds;
        _lastExposureTicks = autoExposure ? now : 0;
        return Math.Clamp(seconds, 0f, 0.25f);
    }

    /// <summary>
    /// The ambient occlusion the forward pass reads: traced with rays against <paramref name="tlas"/> when <paramref name="traced"/> (it replaces GTAO's horizon pass, whether GTAO is on or not; after "Build TLAS", which wrote
    /// the structure), else GTAO's horizon pass; both after the depth prepass, and denoised by GTAO's second pass.
    /// </summary>
    private ImageHandle AddAmbientOcclusion(RenderGraph graph, RenderSettings settings, ulong frameAddress, ImageHandle depth, uint width, uint height, uint frameIndex, bool traced, BufferHandle tlas, ulong tlasAddress)
    {
        ImageHandle raw = graph.CreateImage("GTAO", new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.Storage | ImageUsage.Sampled));
        ImageHandle denoised = graph.CreateImage("GTAO denoise", new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.Storage | ImageUsage.Sampled));
        float radius = float.IsFinite(settings.GtaoRadius) ? MathF.Max(settings.GtaoRadius, 0.05f) : 0.75f;
        float strength = float.IsFinite(settings.GtaoStrength) ? MathF.Max(settings.GtaoStrength, 0f) : 1f;
        var push = new GpuGtaoPush { Frame = frameAddress, Width = width, Height = height, FrameIndex = frameIndex, Radius = radius, Strength = strength };

        if (traced)
        {
            uint rays = (uint)Math.Clamp(settings.RayTracedAoRays, 1, 8);
            graph.AddPass("RT AO", PassType.Compute, pass =>
            {
                pass.ReadSampled(depth);
                pass.ReadAccelerationStructure(tlas);
                pass.WriteStorage(raw);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_rtAo.Current.Compute);
                    context.Recorder.PushConstants(new GpuRtAoPush
                    {
                        Frame = frameAddress,
                        Tlas = tlasAddress,
                        Depth = context.Image(depth).SampledIndex,
                        Output = context.Image(raw).StorageIndex,
                        Width = width,
                        Height = height,
                        FrameIndex = frameIndex,
                        Rays = rays,
                        Radius = radius,
                        Strength = strength,
                    });
                    context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
                });
            });
        }
        else
        {
            graph.AddPass("GTAO", PassType.Compute, pass =>
            {
                pass.ReadSampled(depth);
                pass.WriteStorage(raw);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_gtao.Current.Compute);
                    context.Recorder.PushConstants(push with { Depth = context.Image(depth).SampledIndex, Output = context.Image(raw).StorageIndex });
                    context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
                });
            });
        }

        graph.AddPass("GTAO denoise", PassType.Compute, pass =>
        {
            pass.ReadSampled(depth);
            pass.ReadSampled(raw);
            pass.WriteStorage(denoised);
            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(_gtao.Current.Denoise);
                context.Recorder.PushConstants(push with { Depth = context.Image(depth).SampledIndex, Input = context.Image(raw).SampledIndex, Output = context.Image(denoised).StorageIndex });
                context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
            });
        });

        return denoised;
    }

    /// <summary>
    /// The TAA resolve: blends <paramref name="hdr"/> with the history of the frames before (reprojected by the depth from the last frame's camera) into this frame's history, which is what the passes after it read. With
    /// <paramref name="debugCopy"/> it also writes a copy for the debug draw (and the particles) to draw over, so that what they draw does not go into the history; with <paramref name="meterCopy"/> the exposure and the bloom read that copy
    /// too, not the history: they see what was drawn over it before they run (the particles).
    /// </summary>
    private TaaResult AddTaa(RenderGraph graph, RenderSettings settings, ulong frameAddress, ImageHandle hdr, ImageHandle depth, uint width, uint height, Double3 cameraPosition, bool debugCopy, bool meterCopy = false)
    {
        int writeSlot = _taaWriteIndex;
        int readSlot = 1 - writeSlot;
        TaaHistoryBuffer historyWriteBuffer = _taaHistory[writeSlot] ??= new TaaHistoryBuffer(_device, width, height, $"TAA history {writeSlot}");
        TaaHistoryBuffer? historyReadBuffer = _taaHistoryValid ? _taaHistory[readSlot] : null;
        bool historyValid = historyReadBuffer is not null;
        ImageHandle historyWrite = graph.ImportImage($"TAA history write {writeSlot}", historyWriteBuffer.Image, historyWriteBuffer.State, ImageState.ShaderRead, output: true, sampledIndex: historyWriteBuffer.SampledIndex, storageIndex: historyWriteBuffer.StorageIndex);
        ImageHandle historyRead = historyValid
            ? graph.ImportImage($"TAA history read {readSlot}", historyReadBuffer!.Image, historyReadBuffer.State, ImageState.ShaderRead, sampledIndex: historyReadBuffer.SampledIndex, storageIndex: historyReadBuffer.StorageIndex)
            : default;
        ImageHandle hdrDebugCopy = debugCopy
            ? graph.CreateImage("HDR TAA debug copy", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, width, height, ImageUsage.ColorAttachment | ImageUsage.Storage | ImageUsage.Sampled))
            : default;

        Vector3 cameraDelta = historyValid ? (Vector3)(cameraPosition - _prevCameraPosition) : Vector3.Zero;
        float blendFactor = float.IsFinite(settings.TaaBlendFactor) ? Math.Clamp(settings.TaaBlendFactor, 0.01f, 1f) : 0.1f;
        Matrix4x4 prevViewProj = historyValid ? _prevUnjitteredViewProj : Matrix4x4.Identity;

        graph.AddPass("TAA", PassType.Compute, pass =>
        {
            pass.ReadSampled(hdr);
            pass.ReadSampled(depth);
            if (historyValid)
            {
                pass.ReadSampled(historyRead);
            }

            pass.WriteStorage(historyWrite);
            if (debugCopy)
            {
                pass.WriteStorage(hdrDebugCopy);
            }

            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(_taa.Current.Resolve);
                context.Recorder.PushConstants(new GpuTaaPush
                {
                    PrevViewProj = prevViewProj,
                    CameraDelta = new Vector4(cameraDelta, blendFactor),
                    Frame = frameAddress,
                    CurrentTexture = context.Image(hdr).SampledIndex,
                    HistoryTexture = historyValid ? context.Image(historyRead).SampledIndex : 0u,
                    DepthTexture = context.Image(depth).SampledIndex,
                    OutputStorage = historyWriteBuffer.StorageIndex,
                    DebugCopyStorage = debugCopy ? context.Image(hdrDebugCopy).StorageIndex : 0u,
                    LinearSampler = _linearClampSamplerIndex,
                    Width = width,
                    Height = height,
                    HistoryValid = historyValid ? 1u : 0u,
                });
                context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
            });
        });

        return new TaaResult(debugCopy && meterCopy ? hdrDebugCopy : historyWrite, debugCopy ? hdrDebugCopy : historyWrite, historyWriteBuffer);
    }

    /// <summary>The frame has run: the history it wrote is the next frame's to read, seen from this frame's camera.</summary>
    private void FinishTaa(TaaHistoryBuffer? written, Double3 cameraPosition, in Matrix4x4 unjitteredViewProj)
    {
        if (written is null)
        {
            return;
        }

        written.State = ImageState.ShaderRead;
        _prevCameraPosition = cameraPosition;
        _prevUnjitteredViewProj = unjitteredViewProj;
        _taaWriteIndex = 1 - _taaWriteIndex;
        _taaHistoryValid = true;
        _taaFrameIndex++;
    }

    /// <summary>
    /// The auto-exposure's passes: the luminance histogram of <paramref name="hdr"/> (measured before the debug lines are drawn: they are display-referred colors, not light; the pixels without depth, the sky's, are
    /// measured when <paramref name="meterSky"/>, and every pixel when there is no <paramref name="depth"/>: the path tracer's), then the exposure it leads to, into the state the next frame's forward pass reads.
    /// </summary>
    private void AddExposurePasses(RenderGraph graph, RenderSettings settings, in ExposurePlan exposure, ulong frameAddress, ImageHandle hdr, ImageHandle depth, uint width, uint height, bool meterSky, BufferHandle state, BufferHandle histogram)
    {
        bool useAdapted = exposure.UseAdapted;
        var push = new GpuExposurePush
        {
            Frame = frameAddress,
            Histogram = _histogram.Address,
            Width = width,
            Height = height,
            Reset = exposure.Reset ? 1u : 0u,
            MinLog2Luminance = ExposureMath.DefaultMinLog2Luminance,
            Log2Range = ExposureMath.DefaultMaxLog2Luminance - ExposureMath.DefaultMinLog2Luminance,
            LowPercentile = Math.Clamp(settings.AutoLowPercentile, 0f, 1f),
            HighPercentile = Math.Clamp(settings.AutoHighPercentile, 0f, 1f),
            MinEv100 = settings.MinEv100,
            MaxEv100 = MathF.Max(settings.MaxEv100, settings.MinEv100),
            SpeedBright = settings.AdaptationSpeedBright,
            SpeedDark = settings.AdaptationSpeedDark,
            DeltaTime = exposure.DeltaTime,
            MeterSky = meterSky ? 1u : 0u,
            DarkSceneBias = settings.AutoDarkSceneBias,
        };

        graph.AddPass("Luminance histogram", PassType.Compute, pass =>
        {
            pass.ReadSampled(hdr);
            if (depth.IsValid)
            {
                pass.ReadSampled(depth);
            }

            pass.ReadWrite(histogram);
            if (useAdapted)
            {
                pass.Read(state);
            }

            pass.Execute(context =>
            {
                GpuExposurePush constants = push;
                constants.Texture = context.Image(hdr).SampledIndex;
                constants.Depth = depth.IsValid ? context.Image(depth).SampledIndex : 0u;
                context.Recorder.BindPipeline(_exposure.Current.Histogram);
                context.Recorder.PushConstants(constants);
                context.Recorder.Dispatch((width + 15) / 16, (height + 15) / 16);
            });
        });

        graph.AddPass("Resolve exposure", PassType.Compute, pass =>
        {
            pass.ReadWrite(histogram);
            pass.ReadWrite(state);
            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(_exposure.Current.Resolve);
                context.Recorder.PushConstants(push);
                context.Recorder.Dispatch(1);
            });
        });
    }

    /// <summary>
    /// Bloom: <paramref name="hdr"/>'s bright parts (above the threshold, with a soft knee) downsampled into a chain of half-size levels, then upsampled back up it, each level adding the one below. Returns the image whose first
    /// level the tone mapper adds (default when bloom is off).
    /// </summary>
    private ImageHandle AddBloom(RenderGraph graph, RenderSettings settings, ImageHandle hdr, uint width, uint height)
    {
        float intensity = float.IsFinite(settings.BloomIntensity) ? MathF.Max(settings.BloomIntensity, 0f) : 0f;
        int mips = settings.Bloom && intensity > 0f ? PostProcessMath.BloomMipCount(width, height) : 0;
        if (mips == 0)
        {
            return default;
        }

        uint bloomWidth = Math.Max(1u, width / 2);
        uint bloomHeight = Math.Max(1u, height / 2);
        float threshold = float.IsFinite(settings.BloomThreshold) ? MathF.Max(settings.BloomThreshold, 0f) : 1f;
        float softKnee = float.IsFinite(settings.BloomSoftKnee) ? Math.Clamp(settings.BloomSoftKnee, 0f, 1f) : 0.5f;
        ImageHandle down = graph.CreateImage("Bloom downsample", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, bloomWidth, bloomHeight, ImageUsage.Storage | ImageUsage.Sampled, MipLevels: (uint)mips));
        for (uint mip = 0; mip < (uint)mips; mip++)
        {
            uint level = mip;
            bool isFirst = level == 0;
            graph.AddPass($"Bloom downsample {level}", PassType.Compute, pass =>
            {
                if (isFirst)
                {
                    pass.ReadSampled(hdr);
                }
                else
                {
                    pass.ReadSampled(down, SubresourceRange.Mip(level - 1));
                }

                pass.WriteStorage(down, SubresourceRange.Mip(level));
                pass.Execute(context =>
                {
                    ResolvedImage src = isFirst ? context.Image(hdr) : context.Image(down, SubresourceRange.Mip(level - 1));
                    ResolvedImage dst = context.Image(down, SubresourceRange.Mip(level));
                    context.Recorder.BindPipeline(_bloom.Current.Downsample);
                    context.Recorder.PushConstants(BloomPush(src, 0, dst, isFirst, threshold, softKnee));
                    context.Recorder.Dispatch((dst.Width + 7) / 8, (dst.Height + 7) / 8);
                });
            });
        }

        if (mips == 1)
        {
            return down;
        }

        ImageHandle up = graph.CreateImage("Bloom upsample", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, bloomWidth, bloomHeight, ImageUsage.Storage | ImageUsage.Sampled, MipLevels: (uint)(mips - 1)));
        for (int mip = mips - 2; mip >= 0; mip--)
        {
            uint level = (uint)mip;
            ImageHandle from = mip == mips - 2 ? down : up;   // the lowest level of the upsample starts from the downsample's last
            graph.AddPass($"Bloom upsample {level}", PassType.Compute, pass =>
            {
                pass.ReadSampled(from, SubresourceRange.Mip(level + 1));
                pass.ReadSampled(down, SubresourceRange.Mip(level));
                pass.WriteStorage(up, SubresourceRange.Mip(level));
                pass.Execute(context =>
                {
                    ResolvedImage src = context.Image(from, SubresourceRange.Mip(level + 1));
                    ResolvedImage add = context.Image(down, SubresourceRange.Mip(level));
                    ResolvedImage dst = context.Image(up, SubresourceRange.Mip(level));
                    context.Recorder.BindPipeline(_bloom.Current.Upsample);
                    context.Recorder.PushConstants(BloomPush(src, add.SampledIndex, dst, false, 0f, 0f));
                    context.Recorder.Dispatch((dst.Width + 7) / 8, (dst.Height + 7) / 8);
                });
            });
        }

        return up;
    }

    private GpuBloomPush BloomPush(ResolvedImage source, uint additive, ResolvedImage output, bool isFirst, float threshold, float softKnee) => new()
    {
        SourceTexture = source.SampledIndex,
        AdditiveTexture = additive,
        OutputStorage = output.StorageIndex,
        Sampler = _linearClampSamplerIndex,
        Width = output.Width,
        Height = output.Height,
        IsFirstPass = isFirst ? 1u : 0u,
        Threshold = threshold,
        SoftKnee = softKnee,
        FilterRadius = 1f,
        SourceWidth = source.Width,
        SourceHeight = source.Height,
    };

    /// <summary>The debug draw's lines and triangles (<see cref="RenderSettings.DebugDraw"/>), over the lit scene in <paramref name="color"/>, tested against <paramref name="depth"/>.</summary>
    private void AddDebugDraw(RenderGraph graph, Frame frame, RenderSettings settings, DebugDraw debug, Double3 cameraPosition, ulong frameAddress, ImageHandle depth, ImageHandle color)
    {
        (ulong lineAddress, int lineCount, ulong triangleAddress, int triangleCount) = _debugDraw.Upload(frame, debug, cameraPosition);
        graph.AddPass("Debug draw", PassType.Graphics, pass =>
        {
            pass.ReadDepth(depth);
            pass.WriteColor(color);
            pass.Execute(context =>
            {
                CommandRecorder recorder = context.Recorder;
                DebugPipelines pipelines = _debugPipelines.Current;
                if (triangleCount > 0)
                {
                    recorder.BindPipeline(pipelines.Triangles);
                    recorder.PushConstants(new GpuDebugPush { Frame = frameAddress, Data = triangleAddress, Thickness = settings.DebugLineWidth, Alpha = 1f });
                    recorder.Draw((uint)triangleCount * 3);
                }

                if (lineCount > 0)
                {
                    if (settings.DebugHiddenAlpha > 0f)
                    {
                        recorder.BindPipeline(pipelines.HiddenLines);
                        recorder.PushConstants(new GpuDebugPush { Frame = frameAddress, Data = lineAddress, Thickness = settings.DebugLineWidth, Alpha = settings.DebugHiddenAlpha });
                        recorder.Draw((uint)lineCount * 6);
                    }

                    recorder.BindPipeline(pipelines.Lines);
                    recorder.PushConstants(new GpuDebugPush { Frame = frameAddress, Data = lineAddress, Thickness = settings.DebugLineWidth, Alpha = 1f });
                    recorder.Draw((uint)lineCount * 6);
                }
            });
        });
    }

    /// <summary>The tone mapping and colour grading of <paramref name="hdr"/>, with the first level of <paramref name="bloom"/> added when there is one, into <paramref name="output"/>.</summary>
    private void AddTonemap(RenderGraph graph, Frame frame, RenderSettings settings, ImageHandle hdr, ImageHandle bloom, ImageHandle output, PixelFormat format)
    {
        bool hasBloom = bloom.IsValid;
        float bloomIntensity = hasBloom ? MathF.Max(settings.BloomIntensity, 0f) : 0f;   // finite: AddBloom made the image only for a positive intensity
        bool data = DebugViews.IsData(settings.Debug);
        uint gradeFrame = _gradeFrameIndex++;
        uint lutIndex = EnsureLut(frame, settings.Lut);
        uint gradeFlags = ColorGradingMath.Prepare(settings, lutIndex, _linearClampSamplerIndex, gradeFrame, out GpuTonemapGrading grading);
        if (data)
        {
            gradeFlags = 0;   // the image is what the display gets
        }

        ulong gradingAddress = 0;
        if (gradeFlags != 0)
        {
            FrameAllocation allocation = frame.Allocate(sizeof(GpuTonemapGrading), 16);
            *(GpuTonemapGrading*)allocation.Memory = grading;
            gradingAddress = allocation.Address;
        }

        graph.AddPass("Tonemap", PassType.Graphics, pass =>
        {
            pass.ReadSampled(hdr);
            if (hasBloom)
            {
                pass.ReadSampled(bloom, SubresourceRange.Mip(0));
            }

            pass.WriteColor(output, Vector4.Zero);
            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(TonemapPipeline(format));
                context.Recorder.PushConstants(new GpuTonemapPush
                {
                    Texture = context.Image(hdr).SampledIndex,
                    Sampler = _clampSamplerIndex,
                    Tonemapper = data ? 2u : (uint)settings.Tonemapper,
                    BloomTexture = hasBloom ? context.Image(bloom, SubresourceRange.Mip(0)).SampledIndex : 0u,
                    BloomSampler = _linearClampSamplerIndex,
                    BloomIntensity = bloomIntensity,
                    GradeFlags = gradeFlags,
                    Grading = gradingAddress,
                });
                context.Recorder.Draw(3);
            });
        });
    }

    private uint EnsureLut(Frame frame, ColorLutData? lut)
    {
        if (ReferenceEquals(_lutData, lut))
        {
            return _lutIndex;
        }

        if (_lutImage is not null)
        {
            frame.Defer(new RetiredLut(_device, _lutImage, _lutIndex));
            _lutImage = null;
            _lutIndex = 0;
        }

        _lutData = lut;
        if (lut is null)
        {
            return 0;
        }

        GpuImage image = _device.CreateImage(
            new ImageDescription(PixelFormat.R8G8B8A8Unorm, (uint)lut.Width, (uint)lut.Height, ImageUsage.Sampled, MipLevels: 1),
            $"Color LUT ({lut.Name})");
        try
        {
            _device.UploadImage(image, lut.Pixels.Span, [new ImageRegion(0, 0, 0, (uint)lut.Width, (uint)lut.Height)], ImageState.ShaderRead);
            uint index = _device.Bindless.AddSampledImage(image);
            _lutImage = image;
            _lutIndex = index;
            return index;
        }
        catch
        {
            image.Dispose();
            _lutData = null;
            throw;
        }
    }

    private Pipeline TonemapPipeline(PixelFormat format)
    {
        lock (_targetFormats)
        {
            _targetFormats.Add(format);
        }

        return _tonemap.Current.For(format);
    }
}
