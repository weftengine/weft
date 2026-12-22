using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Environments;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>What the sky of a frame gives the forward pass (<c>FrameData</c>'s environment fields) and the sun's light.</summary>
internal readonly record struct SkyLighting(Vector3 SunColor, UInt4 Environment, Vector4 Scale, Vector4 Rotation, ulong Irradiance);

/// <summary>
/// The sky and the image-based lighting of a <see cref="SkyEnvironment"/>: the atmosphere's tables, the cube map of the sky or of an environment map, its prefiltered specular mips and its irradiance, and the
/// draw of the sky behind the scene. <see cref="SceneRenderer"/> makes one the first time it renders a sky. Everything it writes it keeps between frames, and only computes again when what it depends on
/// changes.
/// <para>
/// A sun that moves captures the sky again over several frames (the cube map, then one mip of the specular map a frame, then the irradiance), into a second set of specular map and irradiance that replaces the
/// first when it is complete, so no frame is lit by a half-made one. The first capture, and a change of source or of map, is done in one frame.
/// </para>
/// </summary>
internal sealed unsafe class SkyRenderer : IDisposable
{
    public const int TransmittanceWidth = 256;
    public const int TransmittanceHeight = 64;
    public const int MultiScatteringSize = 32;
    public const int SkyViewWidth = 192;
    public const int SkyViewHeight = 108;

    /// <summary>The side of the faces of the cube map of the atmosphere's sky.</summary>
    public const int CaptureSize = 128;

    /// <summary>The samples of each texel of the prefiltered map: of the atmosphere (smooth, and captured while a game runs), and of an environment map (which may have a small bright sun in it).</summary>
    public const int AtmosphereSamples = 128;
    public const int MapSamples = 256;

    // The side of the faces the irradiance is summed over: nine coefficients hold nothing finer.
    private const int IrradianceFaceSize = 32;

    // How far the sun turns (the chord between the unit vectors, about 0.1 degrees) before the sky is captured again.
    private const float SunTolerance = 0.002f;

    private const PixelFormat Format = PixelFormat.R16G16B16A16Sfloat;

    private sealed record Pipelines(Pipeline Transmittance, Pipeline MultiScattering, Pipeline SkyView, Pipeline Capture, Pipeline Downsample, Pipeline Prefilter, Pipeline Irradiance, Pipeline Sky);

    // An image the renderer keeps: its bindless index as a sampled image, and (for a table of one level) as a storage image.
    private sealed class Persistent : IDisposable
    {
        private readonly GraphicsDevice _device;

        public Persistent(GraphicsDevice device, in ImageDescription description, string name)
        {
            _device = device;
            GpuImage image = Image = device.CreateImage(description, name);

            // Ready to be sampled from the start, so that a graph can import it as that whatever part of it was written (an upload brings its own transitions).
            if ((description.Usage & ImageUsage.Storage) != 0)
            {
                device.Immediate.Submit(recorder => recorder.Barrier(ImageBarrier.For(image, ImageState.Undefined, ImageState.ShaderRead)));
            }

            Sampled = device.Bindless.AddSampledImage(Image);
            if (description.MipLevels == 1 && !description.Cube && (description.Usage & ImageUsage.Storage) != 0)
            {
                Storage = device.Bindless.AddStorageImage(Image.View);
            }
        }

        public GpuImage Image { get; }

        public uint Sampled { get; }

        public uint Storage { get; }

        public void Dispose()
        {
            _device.Bindless.RemoveSampledImage(Sampled);
            if (Storage != 0)
            {
                _device.Bindless.RemoveStorageImage(Storage);
            }

            Image.Dispose();
        }
    }

    // A prefiltered specular map and the irradiance that goes with it.
    private sealed class Lighting(GraphicsDevice device, int size) : IDisposable
    {
        public int Size { get; } = size;

        public Persistent Specular { get; } = new(device, new ImageDescription(Format, (uint)size, (uint)size, ImageUsage.Storage | ImageUsage.Sampled | ImageUsage.TransferSource, MipLevels: (uint)IblMath.PrefilterMipCount(size), ArrayLayers: 1, Cube: true), "Prefiltered environment");

        public GpuBuffer Irradiance { get; } = device.CreateBuffer(new byte[IblMath.ShCount * sizeof(Vector4)], BufferUsage.Storage, "Environment irradiance");

        public void Dispose()
        {
            Specular.Dispose();
            Irradiance.Dispose();
        }
    }

    // What a capture of the atmosphere depends on.
    private readonly record struct CaptureKey(Vector3 ToSun, float Altitude, Vector3 Albedo)
    {
        public bool Differs(in CaptureKey other) =>
            Vector3.Distance(ToSun, other.ToSun) > SunTolerance
            || MathF.Abs(Altitude - other.Altitude) > MathF.Max(0.05f, 0.05f * other.Altitude)
            || Albedo != other.Albedo;
    }

    private readonly GraphicsDevice _device;
    private readonly ReloadablePipelines<Pipelines> _pipelines;
    private readonly GpuSampler _sampler;
    private readonly uint _samplerIndex;
    private readonly Persistent _transmittance;
    private readonly Persistent _multiScattering;
    private readonly Persistent _skyView;
    private Persistent? _capture;
    private Lighting? _front;
    private Lighting? _back;

    private Persistent? _map;
    private EnvironmentData? _mapData;

    private Pipelines? _computedWith;
    private bool _transmittanceDone;
    private Vector3? _multiScatteringAlbedo;
    private (float SunMu, float Altitude, Vector3 Albedo)? _skyViewKey;

    // What the front lighting was made of: a CaptureKey for the atmosphere, the EnvironmentData for a map, null for nothing yet.
    private object? _frontSource;

    // The step of a capture that is spread over frames (0: the cube map, 1 to n: the prefiltered mips, n + 1: the irradiance), or -1.
    private int _step = -1;
    private CaptureKey _stepKey;

    // The frame's plan, made by Prepare and carried out by AddPasses.
    private bool _atmosphere;
    private bool _needTransmittance;
    private bool _needMultiScattering;
    private bool _needSkyView;
    private bool _needCapture;
    private readonly List<int> _mips = [];
    private bool _needIrradiance;
    private Lighting? _target;
    private GpuAtmospherePush _push;
    private float _altitude;
    private Vector3 _toSun;
    private float _brightness = 1f;

    private ImageHandle _transmittanceHandle;
    private ImageHandle _skyViewHandle;
    private ImageHandle _frontHandle;
    private BufferHandle _irradianceHandle;

    public SkyRenderer(GraphicsDevice device, ShaderLibrary shaders)
    {
        _device = device;
        _pipelines = new ReloadablePipelines<Pipelines>(shaders, "Sky pipelines", ["shaders://atmosphere.slang", "shaders://ibl.slang", "shaders://sky.slang"], scope =>
        {
            CompiledShader atmosphere = shaders.Load("shaders://atmosphere.slang", backend: device.ShaderBackend);
            CompiledShader ibl = shaders.Load("shaders://ibl.slang", backend: device.ShaderBackend);
            CompiledShader sky = shaders.Load("shaders://sky.slang", backend: device.ShaderBackend);
            Pipeline Compute(CompiledShader shader, string entry, string name) => scope.Add(device.CreateComputePipeline(shader.Code(entry), name));
            return new Pipelines(
                Compute(atmosphere, "transmittanceTable", "Sky transmittance"),
                Compute(atmosphere, "multiScatteringTable", "Sky multi-scattering"),
                Compute(atmosphere, "skyViewTable", "Sky view"),
                Compute(atmosphere, "captureSky", "Sky capture"),
                Compute(ibl, "downsampleFace", "Sky capture mips"),
                Compute(ibl, "prefilterFace", "Environment prefilter"),
                Compute(ibl, "projectSh", "Environment irradiance"),
                scope.Add(device.CreateGraphicsPipeline(
                    new GraphicsPipelineDescription(sky.Code("skyVs"), sky.Code("skyFs"), [Format], PixelFormat.D32Sfloat, CullMode: CullMode.None, DepthTest: true), "Sky")));
        });

        _sampler = device.CreateSampler(SamplerDescription.LinearClamp, "Environment sampler");
        _samplerIndex = device.Bindless.AddSampler(_sampler);
        _transmittance = Table(TransmittanceWidth, TransmittanceHeight, "Sky transmittance");
        _multiScattering = Table(MultiScatteringSize, MultiScatteringSize, "Sky multi-scattering");
        _skyView = Table(SkyViewWidth, SkyViewHeight, "Sky view");

        Persistent Table(int width, int height, string name) => new(device, new ImageDescription(Format, (uint)width, (uint)height, ImageUsage.Storage | ImageUsage.Sampled | ImageUsage.TransferSource), name);
    }

    /// <summary>The transmittance table, for tests.</summary>
    internal GpuImage TransmittanceImage => _transmittance.Image;

    /// <summary>The sky-view table, for tests.</summary>
    internal GpuImage SkyViewImage => _skyView.Image;

    /// <summary>The prefiltered specular map the last frame was lit by, for tests.</summary>
    internal GpuImage SpecularImage => _front!.Specular.Image;

    /// <summary>The irradiance the last frame was lit by, for tests.</summary>
    internal Vector3[] ReadIrradiance()
    {
        byte[] bytes = _device.ReadBuffer(_front!.Irradiance, 0, IblMath.ShCount * sizeof(Vector4));
        var result = new Vector3[IblMath.ShCount];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new Vector3(BitConverter.ToSingle(bytes, i * 16), BitConverter.ToSingle(bytes, (i * 16) + 4), BitConverter.ToSingle(bytes, (i * 16) + 8));
        }

        return result;
    }

    public void ApplyShaderChanges(Frame frame) => _pipelines.Apply(frame);

    public void WaitForShaderRebuilds() => _pipelines.WaitForPending();

    /// <summary>Plans the frame's work for a sky and says what the frame data is. <paramref name="map"/> is not null for an environment map.</summary>
    public SkyLighting Prepare(Frame frame, in SkyEnvironment sky, EnvironmentData? map, Vector3 toSun, Vector3 sunColor, double cameraHeight)
    {
        if (!ReferenceEquals(_computedWith, _pipelines.Current))
        {
            // A shader changed: everything is computed again.
            _computedWith = _pipelines.Current;
            _transmittanceDone = false;
            _multiScatteringAlbedo = null;
            _skyViewKey = null;
            _frontSource = null;
            _step = -1;
        }

        _atmosphere = map is null;
        _needTransmittance = _needMultiScattering = _needSkyView = _needCapture = _needIrradiance = false;
        _mips.Clear();
        _target = null;

        float stops = float.IsFinite(sky.BrightnessStops) ? Math.Clamp(sky.BrightnessStops, -32f, 32f) : 0f;
        float brightness = MathF.Pow(2f, stops);
        _brightness = brightness;
        Vector3 scale;
        var rotation = new Vector4(1f, 0f, 0f, 0f);
        Vector3 sunlight = sunColor;
        if (map is null)
        {
            _altitude = AtmosphereMath.AltitudeKm(cameraHeight);
            _toSun = toSun;
            Vector3 albedo = Vector3.Clamp(sky.GroundAlbedo, Vector3.Zero, Vector3.One);
            albedo = new Vector3(float.IsNaN(albedo.X) ? 0f : albedo.X, float.IsNaN(albedo.Y) ? 0f : albedo.Y, float.IsNaN(albedo.Z) ? 0f : albedo.Z);
            PlanAtmosphere(frame, albedo);
            scale = sunColor * brightness; // the tables and the capture are for a sun of unit illuminance
            sunlight = sunColor * AtmosphereMath.SunlightAt(_altitude, toSun.Y);
        }
        else
        {
            PlanMap(frame, map);
            scale = new Vector3(brightness);
            float turn = float.IsFinite(sky.Rotation) ? sky.Rotation : 0f;
            rotation = new Vector4(MathF.Cos(turn), MathF.Sin(turn), 0f, 0f);
        }

        Lighting lit = _front!;
        return new SkyLighting(
            sunlight,
            new UInt4(lit.Specular.Sampled, _samplerIndex, lit.Specular.Image.Description.MipLevels, 1),
            new Vector4(scale, 0f),
            rotation,
            lit.Irradiance.Address);
    }

    private void PlanAtmosphere(Frame frame, Vector3 albedo)
    {
        _needTransmittance = !_transmittanceDone;
        _needMultiScattering = _needTransmittance || _multiScatteringAlbedo != albedo;
        (float SunMu, float Altitude, Vector3 Albedo) view = (_toSun.Y, _altitude, albedo);
        _needSkyView = _needMultiScattering || _skyViewKey is not { } old || MathF.Abs(old.SunMu - view.SunMu) > 1e-5f || MathF.Abs(old.Altitude - _altitude) > 0.001f || old.Albedo != albedo;
        _transmittanceDone = true;
        _multiScatteringAlbedo = albedo;
        if (_needSkyView)
        {
            _skyViewKey = view;
        }

        _push = new GpuAtmospherePush
        {
            Sampler = _samplerIndex,
            Transmittance = _transmittance.Sampled,
            MultiScattering = _multiScattering.Sampled,
            SkyView = _skyView.Sampled,
            Size = CaptureSize,
            Altitude = _altitude,
            SunDirection = new Vector4(_toSun, 0f),
            GroundAlbedo = new Vector4(albedo, 0f),
        };

        _capture ??= new Persistent(_device, new ImageDescription(Format, CaptureSize, CaptureSize, ImageUsage.Storage | ImageUsage.Sampled, MipLevels: (uint)(BitOperations.Log2(CaptureSize) + 1), ArrayLayers: 1, Cube: true), "Sky capture");
        EnsureLighting(frame, CaptureSize);

        var key = new CaptureKey(_toSun, _altitude, albedo);
        int mipCount = IblMath.PrefilterMipCount(CaptureSize);
        if (_frontSource is not CaptureKey captured)
        {
            // Nothing to show yet (or something else was): the whole capture now.
            _step = -1;
            _needCapture = true;
            for (int mip = 0; mip < mipCount; mip++)
            {
                _mips.Add(mip);
            }

            _needIrradiance = true;
            _target = _back;
            Finish(key);
            return;
        }

        if (_step < 0)
        {
            if (!key.Differs(captured))
            {
                return;
            }

            _step = 0;
            _stepKey = key;
        }

        _target = _back;
        if (_step == 0)
        {
            _needCapture = true;
        }
        else if (_step <= mipCount)
        {
            _mips.Add(_step - 1);
        }
        else
        {
            _needIrradiance = true;
            _step = -1;
            Finish(_stepKey);
            return;
        }

        _step++;
    }

    private void PlanMap(Frame frame, EnvironmentData map)
    {
        _step = -1;
        if (!ReferenceEquals(map, _mapData))
        {
            Persistent cube = Upload(map);
            if (_map is not null)
            {
                frame.Defer(_map);
            }

            _map = cube;
            _mapData = map;
        }

        EnsureLighting(frame, IblMath.PrefilteredSize(map.Size));
        if (ReferenceEquals(_frontSource, map))
        {
            return;
        }

        for (int mip = 0; mip < IblMath.PrefilterMipCount(_back!.Size); mip++)
        {
            _mips.Add(mip);
        }

        _needIrradiance = true;
        _target = _back;
        Finish(map);
    }

    // The back set is complete at the end of this frame's passes, which run before the forward pass reads it: it is the front one from now.
    private void Finish(object source)
    {
        _frontSource = source;
        (_front, _back) = (_back, _front);
    }

    private void EnsureLighting(Frame frame, int size)
    {
        if (_back?.Size == size)
        {
            return;
        }

        if (_front is not null)
        {
            frame.Defer(_front);
        }

        if (_back is not null)
        {
            frame.Defer(_back);
        }

        _front = new Lighting(_device, size);
        _back = new Lighting(_device, size);
        _frontSource = null;
        _step = -1;
    }

    private Persistent Upload(EnvironmentData map)
    {
        var cube = new Persistent(_device, new ImageDescription(Format, (uint)map.Size, (uint)map.Size, ImageUsage.Sampled | ImageUsage.TransferDestination, MipLevels: (uint)map.MipCount, ArrayLayers: 1, Cube: true), "Environment map");
        try
        {
            long total = 0;
            foreach (ReadOnlyMemory<byte> level in map.Levels)
            {
                total += level.Length;
            }

            var data = new byte[total];
            var regions = new ImageRegion[map.MipCount * CubeMap.Faces];
            int offset = 0;
            for (int mip = 0; mip < map.MipCount; mip++)
            {
                map.Levels[mip].Span.CopyTo(data.AsSpan(offset));
                uint side = (uint)Math.Max(1, map.Size >> mip);
                int faceBytes = map.Levels[mip].Length / CubeMap.Faces;
                for (int face = 0; face < CubeMap.Faces; face++)
                {
                    regions[(mip * CubeMap.Faces) + face] = new ImageRegion((ulong)(offset + (face * faceBytes)), (uint)mip, (uint)face, side, side);
                }

                offset += map.Levels[mip].Length;
            }

            _device.UploadImage(cube.Image, data, regions, ImageState.ShaderRead);
            return cube;
        }
        catch
        {
            cube.Dispose();
            throw;
        }
    }

    private static ImageHandle Import(RenderGraph graph, string name, Persistent image) =>
        graph.ImportImage(name, image.Image, ImageState.ShaderRead, ImageState.ShaderRead, output: true, sampledIndex: image.Sampled);

    /// <summary>Adds the passes <see cref="Prepare"/> planned.</summary>
    public void AddPasses(RenderGraph graph)
    {
        Lighting front = _front!;
        _irradianceHandle = graph.ImportBuffer("Environment irradiance", front.Irradiance, BufferState.ShaderRead, BufferState.ShaderRead, output: _needIrradiance);
        ImageHandle source = default;
        if (_atmosphere)
        {
            _transmittanceHandle = Import(graph, "Sky transmittance", _transmittance);
            ImageHandle multiScattering = Import(graph, "Sky multi-scattering", _multiScattering);
            _skyViewHandle = Import(graph, "Sky view", _skyView);
            AddAtmospherePasses(graph, multiScattering);
            if (_target is not null)
            {
                source = Import(graph, "Sky capture", _capture!);
                if (_needCapture)
                {
                    AddCapturePasses(graph, source);
                }
            }
        }

        // The prefiltered map the forward pass reads: this frame's passes may be the ones that make it.
        _frontHandle = Import(graph, "Prefiltered environment", front.Specular);
        if (_target is not { } target)
        {
            return;
        }

        bool complete = ReferenceEquals(target, front);
        ImageHandle specular = complete ? _frontHandle : Import(graph, "Next prefiltered environment", target.Specular);
        BufferHandle irradiance = default;
        if (_needIrradiance)
        {
            irradiance = complete ? _irradianceHandle : graph.ImportBuffer("Next environment irradiance", target.Irradiance, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        }

        int sourceSize = _atmosphere ? CaptureSize : _mapData!.Size;
        uint sourceIndex = _atmosphere ? _capture!.Sampled : _map!.Sampled;
        int mipCount = IblMath.PrefilterMipCount(target.Size);
        foreach (int mip in _mips)
        {
            AddPrefilterPass(graph, specular, source, mip, new GpuIblPush
            {
                Source = sourceIndex,
                Sampler = _samplerIndex,
                Size = (uint)(target.Size >> mip),
                SourceSize = (uint)sourceSize,
                SampleCount = (uint)(_atmosphere ? AtmosphereSamples : MapSamples),
                Roughness = IblMath.RoughnessForMip(mip, mipCount),
            });
        }

        if (_needIrradiance)
        {
            int faceSize = Math.Min(IrradianceFaceSize, sourceSize);
            var push = new GpuIblPush
            {
                Irradiance = target.Irradiance.Address,
                Source = sourceIndex,
                Sampler = _samplerIndex,
                Size = (uint)faceSize,
                Lod = BitOperations.Log2((uint)(sourceSize / faceSize)),
            };
            bool atmosphere = _atmosphere;
            graph.AddPass("Environment irradiance", PassType.Compute, pass =>
            {
                if (atmosphere)
                {
                    pass.ReadSampled(source);
                }

                pass.Write(irradiance);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_pipelines.Current.Irradiance);
                    context.Recorder.PushConstants(push);
                    context.Recorder.Dispatch(1);
                });
            });
        }
    }

    private void AddAtmospherePasses(RenderGraph graph, ImageHandle multiScattering)
    {
        if (_needTransmittance)
        {
            GpuAtmospherePush push = _push;
            push.Output = _transmittance.Storage;
            ImageHandle transmittance = _transmittanceHandle;
            graph.AddPass("Sky transmittance", PassType.Compute, pass =>
            {
                pass.WriteStorage(transmittance);
                pass.Execute(context => Dispatch(context.Recorder, _pipelines.Current.Transmittance, push, TransmittanceWidth, TransmittanceHeight));
            });
        }

        if (_needMultiScattering)
        {
            GpuAtmospherePush push = _push;
            push.Output = _multiScattering.Storage;
            ImageHandle transmittance = _transmittanceHandle;
            graph.AddPass("Sky multi-scattering", PassType.Compute, pass =>
            {
                pass.ReadSampled(transmittance);
                pass.WriteStorage(multiScattering);
                pass.Execute(context => Dispatch(context.Recorder, _pipelines.Current.MultiScattering, push, MultiScatteringSize, MultiScatteringSize));
            });
        }

        if (_needSkyView)
        {
            GpuAtmospherePush push = _push;
            push.Output = _skyView.Storage;
            ImageHandle transmittance = _transmittanceHandle;
            ImageHandle skyView = _skyViewHandle;
            graph.AddPass("Sky view", PassType.Compute, pass =>
            {
                pass.ReadSampled(transmittance);
                pass.ReadSampled(multiScattering);
                pass.WriteStorage(skyView);
                pass.Execute(context => Dispatch(context.Recorder, _pipelines.Current.SkyView, push, SkyViewWidth, SkyViewHeight));
            });
        }
    }

    private static void Dispatch<T>(CommandRecorder recorder, Pipeline pipeline, T push, int width, int height)
        where T : unmanaged
    {
        recorder.BindPipeline(pipeline);
        recorder.PushConstants(push);
        recorder.Dispatch((uint)(width + 7) / 8, (uint)(height + 7) / 8);
    }

    // The sky into the cube map's first level, then its mips.
    private void AddCapturePasses(RenderGraph graph, ImageHandle capture)
    {
        GpuAtmospherePush push = _push;
        ImageHandle skyView = _skyViewHandle;
        graph.AddPass("Sky capture", PassType.Compute, pass =>
        {
            pass.ReadSampled(skyView);
            for (uint face = 0; face < CubeMap.Faces; face++)
            {
                pass.WriteStorage(capture, SubresourceRange.Of(0, face));
            }

            pass.Execute(context =>
            {
                for (uint face = 0; face < CubeMap.Faces; face++)
                {
                    GpuAtmospherePush constants = push;
                    constants.Face = face;
                    constants.Output = context.Image(capture, SubresourceRange.Of(0, face)).StorageIndex;
                    Dispatch(context.Recorder, _pipelines.Current.Capture, constants, CaptureSize, CaptureSize);
                }
            });
        });

        int levels = BitOperations.Log2(CaptureSize) + 1;
        for (int level = 1; level < levels; level++)
        {
            uint mip = (uint)level;
            graph.AddPass($"Sky capture mip {mip}", PassType.Compute, pass =>
            {
                for (uint face = 0; face < CubeMap.Faces; face++)
                {
                    pass.ReadSampled(capture, SubresourceRange.Of(mip - 1, face));
                    pass.WriteStorage(capture, SubresourceRange.Of(mip, face));
                }

                pass.Execute(context =>
                {
                    int size = CaptureSize >> (int)mip;
                    for (uint face = 0; face < CubeMap.Faces; face++)
                    {
                        var constants = new GpuIblPush
                        {
                            Source = context.Image(capture, SubresourceRange.Of(mip - 1, face)).SampledIndex,
                            Output = context.Image(capture, SubresourceRange.Of(mip, face)).StorageIndex,
                            Size = (uint)size,
                        };
                        Dispatch(context.Recorder, _pipelines.Current.Downsample, constants, size, size);
                    }
                });
            });
        }
    }

    private void AddPrefilterPass(RenderGraph graph, ImageHandle specular, ImageHandle capture, int mip, GpuIblPush push)
    {
        bool atmosphere = _atmosphere;
        graph.AddPass($"Environment prefilter mip {mip}", PassType.Compute, pass =>
        {
            if (atmosphere)
            {
                pass.ReadSampled(capture);
            }

            for (uint face = 0; face < CubeMap.Faces; face++)
            {
                pass.WriteStorage(specular, SubresourceRange.Of((uint)mip, face));
            }

            pass.Execute(context =>
            {
                for (uint face = 0; face < CubeMap.Faces; face++)
                {
                    GpuIblPush constants = push;
                    constants.Face = face;
                    constants.Output = context.Image(specular, SubresourceRange.Of((uint)mip, face)).StorageIndex;
                    Dispatch(context.Recorder, _pipelines.Current.Prefilter, constants, (int)push.Size, (int)push.Size);
                }
            });
        });
    }

    /// <summary>Says what the forward pass reads of the sky.</summary>
    public void DeclareReads(PassBuilder pass)
    {
        pass.ReadSampled(_frontHandle);
        pass.Read(_irradianceHandle);
        if (_atmosphere)
        {
            pass.ReadSampled(_transmittanceHandle);
            pass.ReadSampled(_skyViewHandle);
        }
    }

    /// <summary>Draws the sky where nothing else is: after the opaque surfaces, before the blended ones.</summary>
    public void Draw(CommandRecorder recorder, ulong frameAddress)
    {
        recorder.BindPipeline(_pipelines.Current.Sky);
        recorder.PushConstants(DrawPush(frameAddress));
        recorder.Draw(3);
    }

    /// <summary>What the sky pass reads: which sky it is (the atmosphere's tables or an environment map), where the images are, the camera's altitude and the direction of the sun. The path tracer reads the same sky with it.</summary>
    internal GpuSkyPush DrawPush(ulong frameAddress) => new()
    {
        Frame = frameAddress,
        Atmosphere = _atmosphere ? 1u : 0u,
        Texture = _atmosphere ? _skyView.Sampled : _map!.Sampled,
        Sampler = _samplerIndex,
        Transmittance = _transmittance.Sampled,
        Altitude = _altitude,
        MapSize = _atmosphere ? 0f : _mapData!.Size,
        SunDirection = new Vector4(_toSun, 1f / _brightness),
    };

    /// <summary>Releases everything. The GPU is idle (<see cref="SceneRenderer.Dispose"/> waits).</summary>
    public void Dispose()
    {
        _pipelines.Dispose();
        _front?.Dispose();
        _back?.Dispose();
        _capture?.Dispose();
        _map?.Dispose();
        _transmittance.Dispose();
        _multiScattering.Dispose();
        _skyView.Dispose();
        _device.Bindless.RemoveSampler(_samplerIndex);
        _sampler.Dispose();
    }
}
