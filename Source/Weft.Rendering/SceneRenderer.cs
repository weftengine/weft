using Weft.Core.Diagnostics;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Content.Materials;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The Forward+ renderer. Every frame it builds a render graph: a GPU culling pass that lists the opaque and masked draws (frustum and, from the second frame, occlusion by a depth pyramid)
/// for the camera and the shadow views, the shadow passes, a depth prepass, a light-culling compute pass over the 16 x 9 x 24 cluster grid,
/// the PBR forward pass (opaque and alpha-masked, the sky of a <see cref="SkyEnvironment"/>, then blended draws far to near), and a tone-mapping pass into the target.
/// What each feature adds is in its own part of the class: SceneRendererInstances.cs, SceneRendererCulling.cs, SceneRendererShadows.cs, SceneRendererRayTracing.cs, SceneRendererGi.cs, SceneRendererPathTracer.cs,
/// SceneRendererTextureFeedback.cs and SceneRendererPostProcess.cs; this part makes the frame from them (<see cref="RenderSource"/>).
/// </summary>
public sealed unsafe partial class SceneRenderer : IDisposable
{
    /// <summary>The most point and spot lights a frame is lit by (<see cref="LimitLights"/>).</summary>
    internal const int MaxLights = 1024;

    private static readonly ProfilerSite s_renderZone = Profiler.Site("Render scene");
    private static readonly ProfilerSite s_gatherZone = Profiler.Site("Gather render world");
    private static readonly ProfilerPlot s_drawsPlot = Profiler.PlotName("Draws");
    private static readonly ProfilerPlot s_culledPlot = Profiler.PlotName("Culled draws");
    private static readonly ProfilerPlot s_lightsPlot = Profiler.PlotName("Lights");

    private readonly GraphicsDevice _device;
    private Frame? _lastFrame;
    private bool _warnedOfLights;
    private readonly SceneGather _gather = new();
    private readonly TransientPool _pool;
    private readonly ShaderLibrary _shaders;
    private readonly ReloadablePipelines<ClusterPipelines> _clusters;
    private readonly ReloadablePipelines<DepthPipelines> _depth;
    private readonly ReloadablePipelines<DepthPipelines> _shadow;
    private readonly ReloadablePipelines<ForwardPipelines> _forward;
    private readonly CustomShaderCache _customShaders;

    // Every group of pipelines, which a shader change rebuilds: the frame applies what was rebuilt before it starts, and they go with the renderer.
    private readonly List<IPipelineGroup> _pipelineGroups;
    private readonly ReloadablePipelines<FogPipelines> _fogBackground;
    private readonly DfgLut _dfg;
    private SkyRenderer? _sky; // made the first time a frame has a SkyEnvironment
    private readonly GpuSampler _clampSampler;
    private readonly uint _clampSamplerIndex;
    private readonly GpuSampler _linearClampSampler;
    private readonly uint _linearClampSamplerIndex;
    private readonly GpuBuffer?[] _clusterBounds;
    private readonly GpuBuffer?[] _clusterLights;
    private readonly Vector4[] _clusterKeys;
    private readonly DeviceShared<GeometryPool> _geometry;
    private readonly DeviceShared<TextureStreamer> _textures;

    // Each group is the pipelines of one shader module (the clusters of two), so a change to a shader rebuilds only the pipelines that use it. [Indexed by double sided: 0 culls back faces, 1 does not.]
    private sealed record FogPipelines(Pipeline Background);

    private sealed record ClusterPipelines(Pipeline Build, Pipeline Cull);

    /// <summary>
    /// What the forward pass reads, besides the frame's record: the depth prepass's depth, the image it lights, the cluster grid's light lists, and what the frame has of these (a default handle when it does not): the texture
    /// feedback it records, the skinned vertices, the adapted exposure, the cull pass's commands (in two phases of occlusion culling: <see cref="TwoPhases"/>), the sky, the shadow maps, the top-level structure (when it traces rays: <see cref="ForwardPipelines"/> of <see cref="RayDefine"/>), the
    /// global illumination's atlases and the ambient occlusion.
    /// </summary>
    private readonly record struct ForwardInputs(
        ImageHandle Depth,
        ImageHandle Hdr,
        BufferHandle ClusterLists,
        BufferHandle Feedback,
        BufferHandle SkinnedVertices,
        BufferHandle AdaptedExposure,
        CullHandles Cull,
        bool TwoPhases,
        bool Sky,
        ImageHandle SunShadowMap,
        ImageHandle LocalShadowAtlas,
        BufferHandle Tlas,
        GiFramePlan? Gi,
        ImageHandle Ao);

    public SceneRenderer(GraphicsDevice device, ShaderLibrary? shaders = null, string? cacheDirectory = null, int framesInFlight = 2)
    {
        _device = device;
        _shaders = shaders ??= ShaderLibrary.Standard(cacheDirectory);

        // The table of the BSDF's energy compensation: generated on the GPU the first time a renderer of this device needs it, and shared by the device's renderers. First, so that when it
        // cannot be made (a lost device, a shader that does not compile) nothing else has been created yet.
        _dfg = DfgLut.Acquire(device, shaders);

        _geometry = DeviceShared<GeometryPool>.Acquire(device, static d => new GeometryPool(d));
        _textures = DeviceShared<TextureStreamer>.Acquire(device, static d => new TextureStreamer(d));
        _pool = new TransientPool(device, framesInFlight);
        _clusterBounds = new GpuBuffer?[framesInFlight];
        _clusterLights = new GpuBuffer?[framesInFlight];
        _clusterKeys = new Vector4[framesInFlight];
        _instanceBuffers = new GpuBuffer?[framesInFlight];
        _skinnedVertices = new GpuBuffer?[framesInFlight];
        _drawCountReadback = new GpuBuffer?[framesInFlight];
        _pendingCounts = new FrameCounts[framesInFlight];
        _feedbackReadback = new GpuBuffer?[framesInFlight];
        _feedbackPending = new int[framesInFlight];
        _giReadback = new GpuBuffer?[framesInFlight];
        _giReadbackPending = new bool[framesInFlight];
        _viewWeights = new int[framesInFlight][];
        _clusteredRanges = new bool[framesInFlight][];
        UseDrawIndirectCount = device.SupportsDrawIndirectCount;

        _cull = new ReloadablePipelines<CullPipelines>(shaders, "Cull pipelines", ["shaders://cull.slang"], scope =>
        {
            CompiledShader cull = shaders.Load("shaders://cull.slang", backend: device.ShaderBackend);
            return new CullPipelines(
                scope.Add(device.CreateComputePipeline(cull.Code("cullInstances"), "Cull instances")),
                scope.Add(device.CreateComputePipeline(cull.Code("cullOccluded"), "Cull occluded instances")));
        });

        _hiz = new ReloadablePipelines<HizPipelines>(shaders, "Depth pyramid pipelines", ["shaders://hiz.slang"], scope =>
        {
            CompiledShader hiz = shaders.Load("shaders://hiz.slang", backend: device.ShaderBackend);
            return new HizPipelines(
                scope.Add(device.CreateComputePipeline(hiz.Code("hizFromDepth"), "Depth pyramid from depth")),
                scope.Add(device.CreateComputePipeline(hiz.Code("hizDownsample"), "Depth pyramid downsample")));
        });

        _clusters = new ReloadablePipelines<ClusterPipelines>(shaders, "Cluster pipelines", ["shaders://cluster_build.slang", "shaders://light_cull.slang"], scope =>
        {
            CompiledShader build = shaders.Load("shaders://cluster_build.slang", backend: device.ShaderBackend);
            CompiledShader cull = shaders.Load("shaders://light_cull.slang", backend: device.ShaderBackend);
            return new ClusterPipelines(
                scope.Add(device.CreateComputePipeline(build.Code("buildClusters"), "Build clusters")),
                scope.Add(device.CreateComputePipeline(cull.Code("cullLights"), "Cull lights")));
        });

        // glTF winds front faces counter-clockwise. The projection flips y instead of the viewport, which keeps the image (and so the winding) as it is.
        _depth = new ReloadablePipelines<DepthPipelines>(shaders, "Depth pipelines", ["shaders://depth.slang"], scope =>
        {
            CompiledShader depth = shaders.Load("shaders://depth.slang", backend: device.ShaderBackend);
            return DepthPipelines.Create(device, scope, depth.Code("depthVs"), depth.Code("depthMaskFs"), "Depth");
        });

        _shadow = new ReloadablePipelines<DepthPipelines>(shaders, "Shadow pipelines", ["shaders://shadow.slang"], scope =>
        {
            CompiledShader shadow = shaders.Load("shaders://shadow.slang", backend: device.ShaderBackend);
            return DepthPipelines.Create(device, scope, shadow.Code("shadowVs"), shadow.Code("shadowMaskFs"), "Shadow");
        });

        _forward = new ReloadablePipelines<ForwardPipelines>(shaders, "Forward pipelines", ["shaders://forward.slang"], scope =>
        {
            CompiledShader forward = shaders.Load("shaders://forward.slang", backend: device.ShaderBackend);
            return ForwardPipelines.Create(device, scope, forward.Code("forwardVs"), forward.Code("forwardFs"));
        });

        _customShaders = new CustomShaderCache(device, shaders);

        _tonemap = new ReloadablePipelines<TonemapPipelines>(shaders, "Tonemap pipelines", ["shaders://tonemap.slang"], scope =>
        {
            CompiledShader tonemap = shaders.Load("shaders://tonemap.slang", backend: device.ShaderBackend);
            var group = new TonemapPipelines(device, scope, tonemap.Code("fullscreenVs"), tonemap.Code("tonemapFs"));
            PixelFormat[] seen;
            lock (_targetFormats)
            {
                seen = [.. _targetFormats];
            }

            foreach (PixelFormat format in seen)
            {
                group.For(format); // made now, off the render thread, for the formats it has drawn to
            }

            return group;
        });

        _exposure = new ReloadablePipelines<ExposurePipelines>(shaders, "Exposure pipelines", ["shaders://exposure.slang"], scope =>
        {
            CompiledShader exposure = shaders.Load("shaders://exposure.slang", backend: device.ShaderBackend);
            return new ExposurePipelines(
                scope.Add(device.CreateComputePipeline(exposure.Code("buildHistogram"), "Luminance histogram")),
                scope.Add(device.CreateComputePipeline(exposure.Code("resolveExposure"), "Resolve exposure")));
        });

        _gtao = new ReloadablePipelines<GtaoPipelines>(shaders, "GTAO pipelines", ["shaders://gtao.slang"], scope =>
        {
            CompiledShader gtao = shaders.Load("shaders://gtao.slang", backend: device.ShaderBackend);
            return new GtaoPipelines(
                scope.Add(device.CreateComputePipeline(gtao.Code("computeGtao"), "Compute GTAO")),
                scope.Add(device.CreateComputePipeline(gtao.Code("denoiseGtao"), "Denoise GTAO")));
        });

        _taa = new ReloadablePipelines<TaaPipelines>(shaders, "TAA pipelines", ["shaders://taa.slang"], scope =>
        {
            CompiledShader taa = shaders.Load("shaders://taa.slang", backend: device.ShaderBackend);
            return new TaaPipelines(scope.Add(device.CreateComputePipeline(taa.Code("resolveTaa"), "Resolve TAA")));
        });

        _bloom = new ReloadablePipelines<BloomPipelines>(shaders, "Bloom pipelines", ["shaders://bloom.slang"], scope =>
        {
            CompiledShader bloom = shaders.Load("shaders://bloom.slang", backend: device.ShaderBackend);
            return new BloomPipelines(
                scope.Add(device.CreateComputePipeline(bloom.Code("bloomDownsample"), "Bloom downsample")),
                scope.Add(device.CreateComputePipeline(bloom.Code("bloomUpsample"), "Bloom upsample")));
        });

        _skinning = new ReloadablePipelines<SkinningPipelines>(shaders, "Skinning pipelines", ["shaders://skinning.slang"], scope =>
        {
            CompiledShader skinning = shaders.Load("shaders://skinning.slang", backend: device.ShaderBackend);
            return new SkinningPipelines(scope.Add(device.CreateComputePipeline(skinning.Code("skinVertices"), "Skin vertices")));
        });

        if (device.SupportsRayQuery)
        {
            _tlasInstances = new ReloadablePipelines<TlasPipelines>(shaders, "Ray tracing pipelines", ["shaders://tlas_instances.slang"], scope =>
            {
                CompiledShader instances = shaders.Load("shaders://tlas_instances.slang", backend: device.ShaderBackend);
                return new TlasPipelines(scope.Add(device.CreateComputePipeline(instances.Code("buildTlasInstances"), "Write TLAS instances")));
            });
        }

        _exposureState = device.CreateBuffer(new byte[4 * sizeof(float)], BufferUsage.Storage, "Exposure state");
        _histogram = device.CreateBuffer(new byte[ExposureMath.HistogramBins * sizeof(uint)], BufferUsage.Storage, "Luminance histogram");

        _debugDraw = new DebugDrawRenderer(device, framesInFlight);
        _debugPipelines = new ReloadablePipelines<DebugPipelines>(shaders, "Debug draw pipelines", ["shaders://debug_draw.slang"], scope =>
        {
            CompiledShader debug = shaders.Load("shaders://debug_draw.slang", backend: device.ShaderBackend);
            var fragment = debug.Code("debugFs");
            PixelFormat[] color = [PixelFormat.R16G16B16A16Sfloat];
            Pipeline Make(string entry, string name, bool depthTest) => scope.Add(device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(debug.Code(entry), fragment, color, PixelFormat.D32Sfloat, CullMode: CullMode.None, DepthTest: depthTest, Blend: BlendMode.Alpha), name));
            return new DebugPipelines(Make("lineVs", "Debug lines", true), Make("lineVs", "Debug lines (hidden)", false), Make("triangleVs", "Debug triangles", true), Make("boundsVs", "Bounds", true));
        });

        _fogBackground = new ReloadablePipelines<FogPipelines>(shaders, "Fog pipelines", ["shaders://fog_background.slang"], scope =>
        {
            CompiledShader fog = shaders.Load("shaders://fog_background.slang", backend: device.ShaderBackend);
            return new FogPipelines(scope.Add(device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(fog.Code("fogVs"), fog.Code("fogFs"), [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: CullMode.None, DepthTest: true, Blend: BlendMode.Premultiplied), "Fog")));
        });

        // The tone mapping pass reads the HDR image 1:1 (it has the output's size, each pixel samples its own texel's centre), so the nearest texel is exactly what linear filtering would give,
        // except that a linear filter also multiplies the neighbours by a weight of zero: an infinite pixel would make that 0 * Inf = NaN on a GPU that does not skip zero weights, and blacken the pixel beside it.
        _clampSampler = device.CreateSampler(SamplerDescription.NearestClamp, "HDR sampler");
        _clampSamplerIndex = device.Bindless.AddSampler(_clampSampler);
        _linearClampSampler = device.CreateSampler(SamplerDescription.LinearClamp, "Post-process sampler");
        _linearClampSamplerIndex = device.Bindless.AddSampler(_linearClampSampler);

        _pipelineGroups = [_clusters, _cull, _hiz, _depth, _shadow, _forward, _forwardRt, _rtAo, _gi, _pathTracer, _customShaders, _tonemap, _exposure, _gtao, _taa, _bloom, _skinning, _debugPipelines, _fogBackground, _particlePipelines, _terrainPipelines, _terrainRtPipelines, _terrainColorPipelines, _geometryViewPipelines, _terrainViewPipelines, _panelPipelines];
        if (_tlasInstances is not null)
        {
            _pipelineGroups.Add(_tlasInstances);
        }
    }

    /// <summary>The library the shaders come from: its <see cref="ShaderLibrary.Errors"/> are what the dev overlay shows when a shader edit does not compile.</summary>
    public ShaderLibrary Shaders => _shaders;

    /// <summary>The sky's resources, for tests; null until a frame has had a <see cref="SkyEnvironment"/>.</summary>
    internal SkyRenderer? Sky => _sky;

    /// <summary>How many times each group of pipelines has been rebuilt after a shader change.</summary>
    internal (int Clusters, int Depth, int Forward, int Tonemap) ShaderRebuilds => (_clusters.Rebuilds, _depth.Rebuilds, _forward.Rebuilds, _tonemap.Rebuilds);

    /// <summary>Waits for the rebuilds in progress (tests); the next <see cref="Render"/> then uses them.</summary>
    internal void WaitForShaderRebuilds()
    {
        foreach (IPipelineGroup group in _pipelineGroups)
        {
            group.WaitForPending();
        }

        _sky?.WaitForShaderRebuilds();
    }

    /// <summary>The graph of the most recent <see cref="Render"/>, for the dev overlay.</summary>
    public GraphPlan? LastPlan { get; private set; }

    /// <summary>
    /// The statistics of a recent frame. The numbers the GPU decides (<see cref="RenderStats.Draws"/> and <see cref="RenderStats.Culled"/> of the opaque and masked draws, which it culls, and <see cref="RenderStats.ShadowDraws"/>) are read back
    /// without waiting, so they are those of the newest frame the GPU has finished (the frame before the one in flight: frames in flight frames ago, and 0 until the first has finished); the rest are this
    /// frame's. <see cref="ReadExactStats"/> waits for the GPU and gives all of the last frame.
    /// </summary>
    public RenderStats? LastStats { get; private set; }

    /// <summary>The cluster light lists the GPU wrote for a frame slot: per cluster the light count, then the light indices. For tests and the dev overlay's statistics.</summary>
    internal uint[] ReadClusterLights(int slot)
    {
        GpuBuffer lists = _clusterLights[slot] ?? throw new InvalidOperationException("That frame slot has not rendered yet.");
        byte[] bytes = _device.ReadBuffer(lists, 0, (int)lists.Size);
        uint[] result = new uint[bytes.Length / sizeof(uint)];
        Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
        return result;
    }

    /// <summary>World texture quality used when uploading textures of newly created models (read when the renderer starts).</summary>
    public TextureQuality TextureQuality { get; set; } = TextureQuality.High;

    /// <summary>The graphics device this renderer draws on.</summary>
    internal GraphicsDevice Device => _device;

    /// <summary>Puts a model on the GPU, with its origin at <paramref name="at"/> in the world (the world's origin by default). The scene owns the model.</summary>
    public RenderScene CreateScene(ModelData model, Double3 at = default) => new(new GpuModel(_device, _geometry.Value, model, TextureQuality, StreamerForNewTextures), at);

    /// <summary>Puts a model on the GPU to place it many times (see <see cref="ModelLibrary"/>, which does it for models by path).</summary>
    public GpuModel CreateModel(ModelData model) => new(_device, _geometry.Value, model, TextureQuality, StreamerForNewTextures);

    /// <summary>
    /// Whether the textures of models and materials made from now on are streamed (see <see cref="TextureStreamer"/>): they start as their small mip levels and gain detail as the camera needs it, within
    /// <see cref="TextureBudgetBytes"/>. On by default; a dev switch like <see cref="RenderSettings.CullDraws"/>: off, every texture is uploaded whole when it is made, as before. A renderer that draws on
    /// a second frame loop of the device (the editor's thumbnails) turns it off; the renderers of one loop share the device's streamer.
    /// </summary>
    public bool TextureStreaming { get; set; } = true;

    private TextureStreamer? StreamerForNewTextures => TextureStreaming ? _textures.Value : null;

    /// <summary>The texture streamer of the device: shared by every renderer on it.</summary>
    internal TextureStreamer Textures => _textures.Value;

    /// <summary>
    /// What the streamed textures of the device may take on the GPU, in bytes; 0 (the default) is half the GPU's memory. The setting <c>graphics.texture_budget_mb</c> sets it. Shared by every renderer on the device.
    /// </summary>
    public ulong TextureBudgetBytes
    {
        get => _textures.Value.BudgetBytes;
        set => _textures.Value.BudgetBytes = value;
    }

    /// <summary>What the texture streamer holds and is doing.</summary>
    public TextureStreamStats TextureStats => _textures.Value.Stats;

    /// <summary>
    /// Loads every streamed texture to the full detail its quality and the budget allow, and waits for it: for what is drawn once (a thumbnail, a screenshot) and for tests that compare images. Call it between frames,
    /// after the models are made: it waits for the GPU.
    /// </summary>
    public void FlushTextures() => _textures.Value.FlushAll();

    /// <summary>The device's pool of model indices (shared with its other renderers).</summary>
    internal GeometryPool Geometry => _geometry.Value;

    /// <summary>
    /// Why this renderer cannot draw with the custom shader, or null when it can (<see cref="CreateMaterial"/> would build it): a game shipped with no shader compiler needs the compiled artifact of the import
    /// (<c>Docs/manual/graphics/custom-material-shaders.md</c>), and says what is missing.
    /// </summary>
    public string? CustomShaderProblem(MaterialShader shader) =>
        shader is { Source: not null } or { Precompiled: true } ? MaterialShaderCompiler.Unusable(_shaders, _device.ShaderBackend, new MaterialShaderSource(shader.Path, shader.Source)) : null;

    /// <summary>The custom material shaders that materials of this renderer hold, for tests.</summary>
    internal CustomShaderCache CustomShaders => _customShaders;

    /// <summary>
    /// Uploads a single material and its textures to the GPU for overriding a model's material. With a <paramref name="shader"/> that has a <see cref="MaterialShader.Source"/> (or is <see cref="MaterialShader.Precompiled"/>) the material is shaded by it
    /// (<c>Docs/manual/graphics/custom-material-shaders.md</c>) once its pipelines are built, which happens on another thread (see <see cref="CustomShaderCache"/>): until then, and when it does not compile
    /// (the error is in <see cref="ShaderLibrary.Errors"/> and the log), the material is shaded as one without a shader.
    /// </summary>
    /// <param name="material">The material.</param>
    /// <param name="textures">Its textures.</param>
    /// <param name="shader">The material's custom shader, or null.</param>
    /// <param name="waitForShader">Waits for the shader's pipelines to be built, for what is drawn once and kept (a thumbnail).</param>
    public GpuMaterialResource CreateMaterial(MaterialData material, IReadOnlyList<TextureData>? textures = null, MaterialShader? shader = null, bool waitForShader = false)
    {
        GpuMaterialResource resource = CreateMaterial(material, shader, custom => new GpuTextureSet(_device, textures ?? [], TextureQuality, StreamerForNewTextures, instrumented: custom is null));
        if (waitForShader)
        {
            resource.Shader?.WaitUntilBuilt();
        }

        return resource;
    }

    /// <summary>The same with textures that materials share: the material takes the caller's hold of each, also when it cannot be made.</summary>
    internal GpuMaterialResource CreateSharingMaterial(MaterialData material, IReadOnlyList<MaterialTexture> textures, MaterialShader? shader) =>
        CreateMaterial(material, shader, _ =>
        {
            try
            {
                foreach (MaterialTexture texture in textures)
                {
                    texture.Upload(_device, TextureQuality, StreamerForNewTextures);
                }

                return new GpuTextureSet(_device, textures);
            }
            catch
            {
                foreach (MaterialTexture texture in textures)
                {
                    texture.Release();
                }

                throw;
            }
        });

    private GpuMaterialResource CreateMaterial(MaterialData material, MaterialShader? shader, Func<CustomShader?, GpuTextureSet> textures)
    {
        CustomShader? custom = shader is { Source: not null } or { Precompiled: true } ? _customShaders.Acquire(new MaterialShaderSource(shader.Path, shader.Source), material.AlphaMode == AlphaMode.Mask) : null;
        try
        {
            return new GpuMaterialResource(_device, material, textures(custom), custom);
        }
        catch
        {
            custom?.Release();
            throw;
        }
    }

    /// <summary>
    /// Leaves the <see cref="MaxLights"/> lights that matter most when the frame has more: those that reach into the view first, then the ones whose reach comes closest to the camera (light from outside the view still
    /// bounces into it). The ones that stay keep their order.
    /// </summary>
    private void LimitLights(in Frustum frustum)
    {
        List<GpuLight> lights = _gather.Lights;
        int count = lights.Count;
        if (count <= MaxLights)
        {
            return;
        }

        if (!_warnedOfLights)
        {
            _warnedOfLights = true;
            Log.Warn("Rendering", $"The frame has {count} point and spot lights and room for {MaxLights}: those in view and closest to the camera are lit, the others are left out (shown once).");
        }

        var order = new int[count];
        var keys = new (bool Outside, float Distance)[count];
        for (int i = 0; i < count; i++)
        {
            Vector4 light = lights[i].PositionRadius;
            var position = new Vector3(light.X, light.Y, light.Z);
            bool outside = false;
            for (int p = 0; p < Frustum.PlaneCount; p++)
            {
                Vector4 plane = frustum[p];
                var normal = new Vector3(plane.X, plane.Y, plane.Z);
                outside |= Vector3.Dot(normal, position) + plane.W < -light.W * normal.Length();
            }

            order[i] = i;
            keys[i] = (outside, position.Length() - light.W);
        }

        Array.Sort(keys, order);
        Array.Sort(order, 0, MaxLights);
        for (int i = 0; i < MaxLights; i++)
        {
            lights[i] = lights[order[i]];
            _gather.LightCastsShadows[i] = _gather.LightCastsShadows[order[i]];
        }

        lights.RemoveRange(MaxLights, count - MaxLights);
        _gather.LightCastsShadows.RemoveRange(MaxLights, count - MaxLights);
    }

    /// <summary>
    /// Records a frame of <paramref name="scene"/> seen by <paramref name="camera"/> into <paramref name="frame"/>, ending with the image in <paramref name="target"/>. A renderer draws one view: call it once a frame, and make
    /// another renderer for a second view (a split screen, a minimap). What it keeps from one frame to the next (the history of TAA, the exposure, the depth pyramid) belongs to that view.
    /// </summary>
    /// <exception cref="InvalidOperationException">This renderer has already drawn into <paramref name="frame"/>.</exception>
    public void Render(Frame frame, RenderScene scene, Camera camera, in RenderTarget target, RenderSettings? settings = null, IRenderOverlay? overlay = null) =>
        RenderSource(frame, scene, camera, target, settings, overlay);

    /// <summary>Records a frame of the entities of <paramref name="world"/> (their models and lights) seen by <paramref name="camera"/>: once a frame, as for a <see cref="RenderScene"/>.</summary>
    /// <exception cref="InvalidOperationException">This renderer has already drawn into <paramref name="frame"/>.</exception>
    public void Render(Frame frame, RenderWorld world, Camera camera, in RenderTarget target, RenderSettings? settings = null, IRenderOverlay? overlay = null) =>
        RenderSource(frame, world, camera, target, settings, overlay);

    /// <summary>
    /// Records a frame of any source of placements (tests make their own). It decides what the frame does (path traced or rasterized, which features trace rays), writes the instances, the lights and the frame's record,
    /// then adds the passes in the order the frame needs them: skinning, the acceleration structures, culling, shadows, depth, clusters, sky, global illumination, light culling, ambient occlusion, the forward pass (or the
    /// path tracer), TAA, exposure, bloom, debug draw, tone mapping and the overlay; and runs the graph.
    /// </summary>
    internal void RenderSource(Frame frame, IRenderSource source, Camera camera, in RenderTarget target, RenderSettings? settings, IRenderOverlay? overlay)
    {
        using ProfilerZone renderZone = Profiler.Zone(s_renderZone);
        settings ??= new RenderSettings();
        if (ReferenceEquals(frame, _lastFrame))
        {
            throw new InvalidOperationException("This renderer has already drawn into this frame: a second view needs a SceneRenderer of its own.");
        }

        _lastFrame = frame;

        // Pipelines rebuilt since the last frame (a shader changed) replace the old ones here, never in the middle of a frame.
        foreach (IPipelineGroup group in _pipelineGroups)
        {
            group.Apply(frame);
        }

        _sky?.ApplyShaderChanges(frame);

        uint width = target.Width;
        uint height = target.Height;
        int slot = frame.SlotIndex;

        // The frame that used this slot before has finished (the frame waited for it): its GPU counts are in the slot's readback buffer, and what it saw of the streamed textures.
        if (_pendingCounts[slot].Valid)
        {
            _publishedCounts = CompleteDrawCounts(slot, _pendingCounts[slot]);
            _pendingCounts[slot].Valid = false;
        }

        ApplyTextureFeedback(slot);

        // The renderer works relative to the camera: the view has no translation, and the instances and lights below are offsets from it.
        Matrix4x4 view = camera.View;
        Matrix4x4 unjitteredProjection = camera.Projection(width / (float)height);
        // The path tracer makes the frame instead of the raster passes (it needs ray queries, and its pipeline): no TAA, no depth, no shadow maps, no clusters.
        bool pathTracing = settings.PathTracing && settings.Debug == DebugView.None && _device.SupportsRayQuery && EnsurePathTracerPipelines();
        // A view of data is shown as it is; the edges of the triangles would tremble with the jitter.
        bool dataView = DebugViews.IsData(settings.Debug);
        bool enableTaa = settings.Taa && !dataView && settings.Debug != DebugView.ShadedWireframe && !pathTracing && width >= 1 && height >= 1;
        Vector2 jitterNdc = enableTaa ? PostProcessMath.TaaJitterNdc(_taaFrameIndex, width, height) : Vector2.Zero;
        Matrix4x4 projection = enableTaa ? PostProcessMath.ApplyJitter(unjitteredProjection, jitterNdc) : unjitteredProjection;
        float near = camera.Near;
        float far = camera.ClusterFar;

        // Per-frame-slot cluster buffers: a slot's bounds are rebuilt when the projection changes, and the GPU is done with the slot by now.
        GpuBuffer bounds = _clusterBounds[slot] ??= _device.CreateBuffer((ulong)(ClusterGrid.Total * 2 * sizeof(Vector4)), BufferUsage.Storage, MemoryKind.DeviceLocal, $"Cluster bounds {slot}");
        GpuBuffer lists = _clusterLights[slot] ??= _device.CreateBuffer((ulong)(ClusterGrid.Total * ClusterGrid.Stride * sizeof(uint)), BufferUsage.Storage, MemoryKind.DeviceLocal, $"Cluster lights {slot}");
        var key = new Vector4(unjitteredProjection.M11, unjitteredProjection.M22, near, far);
        bool rebuild = !pathTracing && _clusterKeys[slot] != key;
        _clusterKeys[slot] = pathTracing ? default : key;   // a path traced frame builds no clusters: the next raster frame builds them again

        PrepareTaaHistory(frame, enableTaa, width, height);
        List<Placement> placements = Gather(frame, source, camera.Position);
        StreamTextures(frame, placements, camera, width, height);
        int instanceCount = CountInstances(placements);

        // The effects that play: given their places in the particle pool (or let go of, with the setting off or a path traced frame), and their jobs written. Null when the frame draws no particles.
        ParticleFramePlan? particlePlan = PlanParticles(frame, settings, pathTracing, camera.Position);
        LastFrameDrewParticles = particlePlan is not null;

        // Global illumination asks for the acceleration structures when there is a volume to light with them (without one it costs nothing: the setting is on by default).
        bool asksForGi = settings.Gi == GiMode.Ddgi && !pathTracing && _gather.GiVolumes.Exists(static v => !v.Volume.Disabled);
        bool rayTracing = PrepareRayTracing(frame, settings, asksForGi);

        // Ray-traced shadows replace the shadow maps (the sun's cascades and the local lights' atlas) for the frames that have the structures and the variant of the forward pass that traces them.
        // The forward pass that traces rays is drawn for the shadows, for the reflections, or for both: one variant of its shader, which each feature switches in the frame's data.
        // The terrains' tiles are instances of the structure too, after the meshes' (the cull pass does not see them: the terrain has its own draws).
        int rayInstanceCount = instanceCount + PrepareTerrainRayTracing(frame, rayTracing);
        bool rayShadows = rayTracing && !pathTracing && settings.RayTracedShadows && settings.Shadows && rayInstanceCount > 0;
        bool rayReflections = rayTracing && !pathTracing && settings.RayTracedReflections && rayInstanceCount > 0;
        bool rayForward = (rayShadows || rayReflections) && EnsureRayForwardPipelines();
        rayShadows &= rayForward;
        rayReflections &= rayForward;
        LastFrameUsedRayForward = rayForward;

        // Global illumination: the volumes' probes are traced and blended into their atlases before the forward pass, which reads them. Without the structures (or a volume) nothing is made and the atlases are let go.
        bool gi = asksForGi && rayTracing && rayInstanceCount > 0 && EnsureGiPipelines();
        GiFramePlan? giPlan = gi ? PlanGi(frame, settings, camera.Position) : null;
        if (!gi)
        {
            ReleaseGi(frame);
        }

        LastFrameUsedGi = gi;

        var pathHash = new PathTraceHash();
        if (!pathTracing)
        {
            ReleasePathTracer(frame);   // the setting is off (or the device cannot): no sum is kept
        }

        Vector3 toSun = _gather.SunDirection.LengthSquared() > 1e-12f ? Vector3.Normalize(_gather.SunDirection) : Vector3.UnitY;

        // The camera's basis is in the rows of its view matrix; the boxes are camera-relative already, so the frustum needs no offset. The cull pass and the CPU culling (blended draws, lights past the limit) test the same planes.
        var basisRight = new Vector3(view.M11, view.M21, view.M31);
        var basisUp = new Vector3(view.M12, view.M22, view.M32);
        var basisForward = new Vector3(-view.M13, -view.M23, -view.M33);
        Frustum cameraFrustum = Frustum.FromCamera(basisRight, basisUp, basisForward, MathF.Tan(camera.VerticalFov * 0.5f), width / (float)height, near);
        Frustum frustum = CullFrustum(settings, camera, cameraFrustum, basisRight, basisUp, basisForward, width / (float)height);
        var lod = new LodChoice(ClusterLodMath.Parameters(unjitteredProjection, height, near, settings.ClusterErrorPixels), _frozenView?.EyeFrom(camera.Position) ?? Vector3.Zero);
        FrameInstances instances = WriteInstances(frame, slot, placements, rayInstanceCount, camera.Position, rayTracing, pathTracing, lod, toSun, ref pathHash);

        // Lights: uploaded every frame so they can move.
        LimitLights(cameraFrustum);
        int lightCount = _gather.Lights.Count;
        FrameAllocation lightMemory = frame.Allocate(Math.Max(1, lightCount) * sizeof(GpuLight), 16);
        var gpuLights = (GpuLight*)lightMemory.Memory;
        for (int i = 0; i < lightCount; i++)
        {
            gpuLights[i] = _gather.Lights[i];
        }

        ExposurePlan exposure = PlanExposure(settings);

        // The sky: the atmosphere, or an environment map that could be read. It lights the scene from every direction and, for the atmosphere, colours the sun by the air its light came through.
        SkyLighting? lighting = null;
        if (_gather.Sky is { } sky && (sky.Source == (byte)SkySource.Atmosphere || (sky.Source == (byte)SkySource.EnvironmentMap && _gather.SkyMap is not null)))
        {
            _sky ??= new SkyRenderer(_device, _shaders);
            lighting = _sky.Prepare(frame, sky, sky.Source == (byte)SkySource.Atmosphere ? null : _gather.SkyMap, toSun, _gather.SunColor, camera.Position.Y);
        }

        bool hasSky = lighting is not null;
        Vector3 sunColor = lighting?.SunColor ?? _gather.SunColor;
        ShadowPlan shadows = PlanShadows(frame, settings, camera, width / (float)height, toSun, instances.TowardSun, sunColor, rayShadows || pathTracing, gpuLights, lightCount);
        int feedbackIds = FeedbackIds(pathTracing);
        (Vector4 Density, Vector4 Color, Vector4 Air) fog = FogMath.Pack(_gather.Fog, camera.Position.Y);

        FrameAllocation dataMemory = frame.Allocate(sizeof(GpuFrameData), 16);
        var frameData = (GpuFrameData*)dataMemory.Memory;
        ulong frameAddress = dataMemory.Address;
        *frameData = new GpuFrameData
        {
            View = view,
            Proj = projection,
            ViewProj = view * projection,
            CameraPosition = Vector4.Zero, // everything is camera-relative
            Screen = new Vector4(width, height, 1f / width, 1f / height),
            ClusterParams = new Vector4(near, far, 1f / MathF.Log(far / near), 0f),
            Counts = new UInt4((uint)lightCount, (uint)settings.Debug, _feedbackFrame++, (uint)feedbackIds),
            SunDirection = new Vector4(toSun, 0f),
            SunColor = new Vector4(sunColor, 0f),
            AmbientSky = new Vector4(_gather.AmbientSky, 0f),
            AmbientGround = new Vector4(_gather.AmbientGround, 0f),
            ProjScale = new Vector4(projection.M11, projection.M22, 0f, 0f),
            Instances = instances.Buffer.Address,
            Lights = lightMemory.Address,
            ClusterBounds = bounds.Address,
            ClusterLights = lists.Address,
            Exposure = new Vector4(exposure.Compensation * ExposureMath.Scale(settings.ManualEv100), exposure.Compensation, exposure.UseAdapted ? 1f : 0f, 0f),
            ExposureState = _exposureState.Address,
            DfgTexture = _dfg.TextureIndex,
            DfgSampler = _dfg.SamplerIndex,
            Environment = lighting?.Environment ?? default,
            EnvironmentScale = lighting?.Scale ?? default,
            EnvironmentRotation = lighting?.Rotation ?? default,
            Irradiance = lighting?.Irradiance ?? 0,
            ShadowCascades = shadows.CascadeAddress,
            LocalShadows = shadows.LocalAddress,
            ShadowMaps = new UInt4(0, 0, 0, shadows.HasSunMaps ? (uint)ShadowMath.CascadeCount : 0u),
            ShadowParams = new Vector4(1f / shadows.CascadeSize, shadows.Distance * 0.9f, shadows.Distance, 1f / shadows.AtlasSize),
            Jitter = new Vector4(jitterNdc.X, jitterNdc.Y, 0f, 0f),
            PostMaps = new UInt4(0, FeedbackPixelMask, 0, 0),
            RayShadows = rayShadows
                ? new Vector4(
                    MathF.Cos(Math.Clamp(float.IsFinite(settings.SunAngularDiameter) ? settings.SunAngularDiameter : 0f, 0f, 20f) * (MathF.PI / 180f) * 0.5f),
                    Math.Clamp(settings.RayTracedShadowSamples, 1, 8),
                    (shadows.SunShadowed ? RayShadowFlags.Sun : 0u) | (shadows.TracedLocal ? RayShadowFlags.Local : 0u),
                    0f)
                : default,
            RayReflections = rayReflections
                ? new Vector4(
                    1f,
                    float.IsFinite(settings.RayTracedReflectionsMaxRoughness) ? Math.Clamp(settings.RayTracedReflectionsMaxRoughness, 0f, 1f) : 0.5f,
                    (shadows.SunShadowed ? RayReflectionFlags.Sun : 0u) | (settings.Shadows && lightCount > 0 ? RayReflectionFlags.Local : 0u),
                    0f)
                : default,
            // Never null, whatever the count: llvmpipe loads the first record before it looks at the count, and a null pointer crashes it. Without volumes the frame record itself is something to read (and nothing uses it).
            GiVolumes = giPlan?.RecordsAddress ?? frameAddress,
            GiCount = (uint)(giPlan?.Volumes.Count ?? 0),
            GiFlagBits = GiNoVisibility ? GiFrameFlags.NoVisibility : 0u,
            Fog0 = fog.Density,
            Fog1 = fog.Color,
            Fog2 = fog.Air,
        };
        if (giPlan is not null)
        {
            giPlan.FrameAddress = frameAddress;
        }

        // The path tracer's sample of the frame: its sum starts again when anything that makes the picture is different from the last frame's.
        (GpuBuffer Buffer, uint SampleIndex, bool Add) pathSample = pathTracing
            ? PlanPathTracedFrame(frame, ref pathHash, settings, width, height, view, unjitteredProjection, camera.Position, rayInstanceCount, new ReadOnlySpan<GpuLight>(gpuLights, lightCount), toSun, sunColor, lighting, fog)
            : default;
        PathTracedLastFrame = pathTracing;

        int blendCulled = CullBlendDraws(frustum, settings.CullDraws);

        // The terrains: their maps brought up to date and the patches each view draws chosen (the depth prepass, the cascades and the forward pass draw them).
        _terrainPlan = PlanTerrain(frame, camera, frustum, shadows, pathTracing, rayForward);

        var graph = new RenderGraph(_device, _pool);
        ImageHandle output = target.Backbuffer is { } back
            ? graph.ImportBackbuffer(back)
            : graph.ImportImage("Output", target.Image!, ImageState.Undefined, target.Sampled ? ImageState.ShaderRead : ImageState.TransferSource, output: true, sampledIndex: target.SampledIndex);
        ImageHandle depth = graph.CreateImage("Depth", new ImageDescription(PixelFormat.D32Sfloat, width, height, ImageUsage.DepthStencilAttachment | ImageUsage.Sampled));
        // The panels in the world: their pictures brought up to date, and those that are seen. A view of data and a path traced frame draw none.
        PanelDraws? panels = PlanPanels(graph, frame, camera, width, height, !pathTracing && !dataView);
        bool scenePanels = panels is { Scene.Count: > 0 };

        ImageHandle hdr = graph.CreateImage("HDR color", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, width, height, ImageUsage.ColorAttachment | ImageUsage.Sampled | (pathTracing ? ImageUsage.Storage : 0)));
        BufferHandle clusterBounds = graph.ImportBuffer("Cluster bounds", bounds, BufferState.ShaderRead, BufferState.ShaderRead);
        BufferHandle clusterLists = graph.ImportBuffer("Cluster lights", lists, BufferState.ShaderRead, BufferState.ShaderRead);
        BufferHandle skinnedVertices = AddSkinningPass(graph, instances.SkinnedVertices);

        // Whatever traces rays reads the top-level structure through the frame's record (or, for the ambient occlusion, its push constants).
        BufferHandle tlas = default;
        ulong tlasAddress = 0;
        if (rayTracing && rayInstanceCount > 0)
        {
            (tlas, tlasAddress) = AddRayTracingPasses(graph, frame, slot, instances, skinnedVertices);
            frameData->Tlas = tlasAddress;
        }
        else
        {
            _rayTracingStats = default;
        }

        // The auto-exposure's buffers are outputs, so the passes that write them are not culled; they stay readable between frames.
        BufferHandle exposureState = default;
        BufferHandle histogram = default;
        if (exposure.Auto)
        {
            exposureState = graph.ImportBuffer("Exposure state", _exposureState, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
            histogram = graph.ImportBuffer("Luminance histogram", _histogram, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        }

        BufferHandle adaptedExposure = exposure.UseAdapted ? exposureState : default;

        Matrix4x4 viewProjUnjittered = view * unjitteredProjection;
        OcclusionPlan occlusion = PlanOcclusion(frame, settings, pathTracing, camera.Position, viewProjUnjittered, near, width, height);
        ImageHandle pyramid = occlusion.Pyramid is not { } pyramidImage
            ? default
            : graph.ImportImage("Depth pyramid", pyramidImage.Image, pyramidImage.Parts, pyramidImage.State, ImageState.ShaderRead, output: true, sampledIndex: pyramidImage.SampledIndex, storageIndex: pyramidImage.StorageIndex);
        CullHandles cull = _ranges.Count > 0 && !pathTracing
            ? AddFrameCull(graph, frame, slot, frameAddress, frustum, shadows, settings.CullDraws, instances.Meshes, occlusion, pyramid, lod)
            : default;
        (ImageHandle sunShadowMap, ImageHandle localShadowAtlas) = AddShadowPasses(graph, shadows, cull, frameAddress, skinnedVertices);

        bool giProbes = giPlan is { Volumes.Count: > 0 } && settings.GiDebugProbes;
        bool hasDebugDraw = settings.DebugDraw is { IsEmpty: false } || giProbes || settings.DebugOptions.ShowBounds || _frozenView is not null;   // all drawn over the picture the same way
        if (!pathTracing)
        {
            AddDepthPasses(graph, frame, frameAddress, depth, cull, occlusion, pyramid, skinnedVertices);
        }
        else if (hasDebugDraw)
        {
            // Nothing is drawn into depth, but the debug draw tests against an image: a cleared one (far everywhere) lets its lines show over the picture.
            graph.AddPass("Depth prepass", PassType.Graphics, pass => pass.WriteDepth(depth));
        }

        // The particles move and spawn after the depth prepass (the depth is there for what comes to need it).
        ParticleHandles particleHandles = particlePlan is not null ? AddParticleSimulation(graph, particlePlan, frameAddress, slot, depth) : default;

        if (rebuild)
        {
            AddClusterPass(graph, "Build clusters", frameAddress, clusterBounds, default, _clusters.Current.Build);
        }

        if (hasSky)
        {
            _sky!.AddPasses(graph);
        }

        if (giPlan is not null)
        {
            // After "Build TLAS" and the sky's passes (the probes' rays read both), before the forward pass that reads the atlases.
            uint giTraceFlags = (shadows.SunShadowed ? GiTraceFlags.SunShadow : 0u) | (settings.Shadows && lightCount > 0 ? GiTraceFlags.LocalShadow : 0u);
            AddGiPasses(graph, giPlan, tlas, slot, giTraceFlags, skinnedVertices, hasSky ? _sky : null);
        }

        if (!pathTracing)
        {
            AddClusterPass(graph, "Cull lights", frameAddress, clusterLists, clusterBounds, _clusters.Current.Cull);
        }

        // The ambient occlusion: traced with rays when the frame has the structures (it replaces GTAO's horizon pass, whether GTAO is on or not), else GTAO's when that is on.
        bool rtAo = rayTracing && !pathTracing && settings.RayTracedAo && tlas.IsValid && EnsureRtAoPipelines();
        ImageHandle ao = (settings.Gtao || rtAo) && !pathTracing
            ? AddAmbientOcclusion(graph, settings, frameAddress, depth, width, height, enableTaa ? (uint)_taaFrameIndex : 0u, rtAo, tlas, tlasAddress)
            : default;

        BufferHandle feedback = AddFeedbackClear(graph, feedbackIds);
        if (pathTracing)
        {
            AddPathTracerPass(graph, settings, pathSample, frameAddress, hdr, width, height, tlas, skinnedVertices, adaptedExposure, hasSky);
        }
        else
        {
            AddForwardPass(graph, settings, frameData, frameAddress, new ForwardInputs(
                depth, hdr, clusterLists, feedback, skinnedVertices, adaptedExposure, cull, occlusion.TwoPhases, hasSky, sunShadowMap, localShadowAtlas, rayForward ? tlas : default, giPlan, ao), background: fog.Density.X > 0f && !dataView);
        }

        AddFeedbackReadback(graph, frame, slot, feedback, feedbackIds);

        // TAA's output is also its history: the particles are drawn into a copy of it (which exposure, bloom and the tone mapper then read), so that they are not blended into the frames that follow.
        TaaResult taa = enableTaa ? AddTaa(graph, settings, frameAddress, hdr, depth, width, height, camera.Position, hasDebugDraw || particlePlan is not null || scenePanels, particlePlan is not null || scenePanels) : new TaaResult(hdr, hdr, null);
        if (DebugViews.IsGeometry(settings.Debug) || settings.Debug == DebugView.ShadedWireframe)
        {
            AddGeometryView(graph, settings.Debug, frameAddress, depth, taa.Tonemap, cull, occlusion.TwoPhases, skinnedVertices);
        }

        if (particlePlan is not null && (!dataView || settings.Debug == DebugView.Overdraw))
        {
            AddParticleDraw(graph, particlePlan, particleHandles, depth, taa.Tonemap, frameAddress, new ForwardInputs(
                depth, hdr, clusterLists, feedback, skinnedVertices, adaptedExposure, cull, occlusion.TwoPhases, hasSky, sunShadowMap, localShadowAtlas, default, giPlan, ao), count: settings.Debug == DebugView.Overdraw, panels);
        }
        else if (panels is not null)
        {
            AddPanelPass(graph, panels, inScene: true, depth, taa.Tonemap, PixelFormat.R16G16B16A16Sfloat, frameAddress);
        }

        if (exposure.Auto)
        {
            // A view of data is not light: nothing in it is measured (its alpha is 0), and the exposure stays.
            // The sky (with the fog in front of it) and the path tracer, which has no depth, are measured too. Not the flat background, also not through a fog: it is a display-referred colour, whose
            // luminance would follow the exposure it is measured for.
            AddExposurePasses(graph, settings, exposure, frameAddress, taa.Post, pathTracing ? default : depth, width, height, (hasSky && !dataView) || pathTracing, exposureState, histogram);
        }

        ImageHandle bloom = dataView ? default : AddBloom(graph, settings, taa.Post, width, height);
        if (giProbes)
        {
            AddGiProbePasses(graph, giPlan!, depth, taa.Tonemap, frameAddress, settings.GiDebugInactive);
        }

        if (settings.DebugDraw is { IsEmpty: false } debug)
        {
            AddDebugDraw(graph, frame, settings, debug, camera.Position, frameAddress, depth, taa.Tonemap);   // over the lit scene
        }

        if (!pathTracing)
        {
            AddCullingLines(graph, frame, settings, camera.Position, frameAddress, instances.Meshes, depth, taa.Tonemap);
        }

        AddTonemap(graph, frame, settings, taa.Tonemap, bloom, output, target.Format);
        if (panels is not null)
        {
            AddPanelPass(graph, panels, inScene: false, depth, output, target.Format, frameAddress);
        }

        overlay?.AddPasses(graph, output, frame);
        graph.Execute(frame);
        if (giPlan is not null)
        {
            FinishGi(giPlan);
        }

        FinishOcclusion(occlusion, camera.Position);
        FinishTaa(taa.Written, camera.Position, viewProjUnjittered);
        LastPlan = graph.Plan;

        // The GPU's counts of this frame are read back when the slot is next used; what is known now (and what the CPU culled and drew) waits with them.
        var counts = new FrameCounts
        {
            TwoPhases = occlusion.TwoPhases,
            Ranges = pathTracing ? 0 : _ranges.Count,
            Views = cull.IsValid ? cull.Views : 0,
            ViewWeights = cull.IsValid ? cull.ViewWeights : [],
            Ranged = pathTracing ? 0 : _ranges.Instances,
            Clustered = pathTracing ? [] : _ranges.ClusteredFlags(ref _clusteredRanges[slot]),
            BlendDrawn = pathTracing ? 0 : _blendDraws.Count,
            BlendCulled = blendCulled,
            Valid = true,
        };
        _pendingCounts[slot] = counts;
        _lastCounts = counts;
        _lastSlot = slot;
        LastStats = new RenderStats(_publishedCounts.Draws, lightCount, rebuild ? ClusterGrid.Total : 0, graph.Plan!.LivePassCount, _publishedCounts.Culled, _publishedCounts.ShadowDraws, _publishedCounts.Occluded, _textures.Value.Stats, _gather.Models, pathTracing ? _pathSamples : 0, _giStats, _publishedCounts.LodClusters, _publishedCounts.LodTriangles, _particles?.Alive ?? 0, _particles?.Instances ?? 0, _particles?.Dropped ?? 0, _terrainPlan?.CameraPatches ?? 0, _terrainPlan?.Capped ?? false);
        Profiler.Plot(s_drawsPlot, _publishedCounts.Draws);
        Profiler.Plot(s_culledPlot, _publishedCounts.Culled);
        Profiler.Plot(s_lightsPlot, lightCount);
        Profiler.Plot(s_particlesPlot, _particles?.Alive ?? 0);
    }

    /// <summary>The frame's placements, models and lights, gathered from <paramref name="source"/>; a model the library gave back goes to <paramref name="frame"/> (the frames in flight that may draw it have finished when this one has).</summary>
    private List<Placement> Gather(Frame frame, IRenderSource source, Double3 cameraPosition)
    {
        using (Profiler.Zone(s_gatherZone))
        {
            _gather.Clear();
            source.Gather(_gather, cameraPosition);
        }

        foreach (IDisposable retired in _gather.Retired)
        {
            frame.Defer(retired);
        }

        _gather.Retired.Clear();
        return _gather.Placements;
    }

    /// <summary>One of the cluster grid's compute passes (a thread per cluster): the build of the clusters' bounds, or the culling of the lights into the clusters' lists (which reads the bounds).</summary>
    private static void AddClusterPass(RenderGraph graph, string name, ulong frameAddress, BufferHandle written, BufferHandle read, Pipeline pipeline)
    {
        graph.AddPass(name, PassType.Compute, pass =>
        {
            ReadIfValid(pass, read);
            pass.Write(written);
            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(pipeline);
                context.Recorder.PushConstants(new GpuFramePush { Frame = frameAddress });
                context.Recorder.Dispatch((ClusterGrid.Total + 63) / 64);
            });
        });
    }

    /// <summary>
    /// The forward pass: the opaque and masked draws the cull pass listed for the camera (and those the second phase of occlusion culling found, when there is one), the sky, then the blended draws far to near; with the
    /// variant that traces rays when the frame has <see cref="ForwardInputs.Tlas"/>. The bindless indices of the frame's transient images (the shadow maps, the ambient occlusion) and the feedback buffer's address go into
    /// the frame's record when the pass is recorded. With <paramref name="background"/> the fog is drawn over the sky, or over the clear colour, before the blended draws.
    /// </summary>
    private void AddForwardPass(RenderGraph graph, RenderSettings settings, GpuFrameData* frameData, ulong frameAddress, ForwardInputs inputs, bool background)
    {
        bool rayForward = inputs.Tlas.IsValid;
        bool data = DebugViews.IsData(settings.Debug);
        bool geometry = DebugViews.IsGeometry(settings.Debug);   // drawn by a pass of its own, over what this one cleared
        CullHandles cull = inputs.Cull;
        graph.AddPass("Forward", PassType.Graphics, pass =>
        {
            pass.ReadDepth(inputs.Depth);
            pass.WriteColor(inputs.Hdr, data ? new Vector4(settings.Debug switch { DebugView.Depth => Vector3.One, DebugView.Overdraw => Vector3.Zero, _ => s_dataBackground }, 0f) : new Vector4(settings.SkyColor, 1f));
            pass.Read(inputs.ClusterLists);
            if (inputs.Feedback.IsValid)
            {
                pass.ReadWrite(inputs.Feedback);
            }

            ReadIfValid(pass, inputs.SkinnedVertices);
            ReadIfValid(pass, inputs.AdaptedExposure);
            cull.DeclareReads(pass);
            if (inputs.Sky)
            {
                _sky!.DeclareReads(pass);
            }

            ReadSampledIfValid(pass, inputs.SunShadowMap);
            ReadSampledIfValid(pass, inputs.LocalShadowAtlas);
            if (rayForward)
            {
                pass.ReadAccelerationStructure(inputs.Tlas);   // ordered after "Build TLAS", which wrote it
            }

            foreach (GiActive volume in inputs.Gi?.Volumes ?? [])
            {
                pass.ReadSampled(volume.IrradianceHandle);   // the diffuse ambient light of the surfaces inside the volume
                pass.ReadSampled(volume.DistanceHandle);
                pass.Read(volume.ProbeHandle);               // where the probes are and whether they count
            }

            ReadSampledIfValid(pass, inputs.Ao);
            pass.Execute(context =>
            {
                if (geometry)
                {
                    return;
                }

                if (inputs.SunShadowMap.IsValid)
                {
                    frameData->ShadowMaps.X = context.Image(inputs.SunShadowMap).SampledIndex;
                }

                if (inputs.LocalShadowAtlas.IsValid)
                {
                    frameData->ShadowMaps.Y = context.Image(inputs.LocalShadowAtlas).SampledIndex;
                }

                if (inputs.Ao.IsValid)
                {
                    frameData->PostMaps.X = context.Image(inputs.Ao).SampledIndex;
                }

                if (inputs.Feedback.IsValid)
                {
                    frameData->Feedback = context.Buffer(inputs.Feedback).Address;
                }

                CommandRecorder recorder = context.Recorder;
                ForwardPipelines pipelines = rayForward ? _forwardRt.Current : _forward.Current;
                if (cull.IsValid)
                {
                    Func<CustomPipelines, Pipeline[]?> customOpaque = rayForward ? static custom => (custom.ForwardRt ?? custom.Forward).Opaque : static custom => custom.Forward.Opaque;
                    DrawIndirect(recorder, frameAddress, context.Buffer(cull.Commands), context.Buffer(cull.Counts), 0, 0, pipelines.Opaque, pipelines.Opaque, customOpaque, customOpaque);
                    if (inputs.TwoPhases)
                    {
                        // What the second phase of occlusion culling found: its view, after the others.
                        DrawIndirect(recorder, frameAddress, context.Buffer(cull.Commands), context.Buffer(cull.Counts), cull.Views, 0, pipelines.Opaque, pipelines.Opaque, customOpaque, customOpaque);
                    }
                }

                DrawTerrain(recorder, frameAddress, 2, 0, 0);
                if (inputs.Sky && !data)
                {
                    _sky!.Draw(recorder, frameAddress);
                }

                if (background)
                {
                    recorder.BindPipeline(_fogBackground.Current.Background);
                    recorder.PushConstants(new GpuFramePush { Frame = frameAddress });
                    recorder.Draw(3);
                }

                DrawAll(recorder, pipelines.Blend, _blendDraws, frameAddress, rayForward ? static custom => (custom.ForwardRt ?? custom.Forward).Blend : static custom => custom.Forward.Blend);
            });
        });
    }

    /// <summary>Declares that <paramref name="pass"/> samples <paramref name="image"/> (a shadow map, the ambient occlusion: what a frame may not have), when the frame has it.</summary>
    private static void ReadSampledIfValid(PassBuilder pass, ImageHandle image)
    {
        if (image.IsValid)
        {
            pass.ReadSampled(image);
        }
    }

    /// <summary>How far a light reaches: its glTF range, or where it falls below a faint threshold when it has none.</summary>
    internal static float EffectiveRadius(LightData light) => EffectiveRadius(light.Color, light.Intensity, light.Range);

    internal static float EffectiveRadius(Vector3 color, float intensity, float range)
    {
        if (range > 0f)
        {
            return range;
        }

        Vector3 emitted = color * intensity;
        return Math.Clamp(MathF.Sqrt(MathF.Max(emitted.X, MathF.Max(emitted.Y, emitted.Z)) / 0.05f), 0.05f, 500f);
    }

    /// <summary>A light for the GPU: <paramref name="offset"/> moves it from the scene's coordinates to ones relative to the camera.</summary>
    internal static GpuLight ToGpu(LightData light, Vector3 offset = default) =>
        ToGpu(light.Kind, light.Position + offset, light.Direction, light.Color, light.Intensity, light.Range, light.InnerConeAngle, light.OuterConeAngle);

    /// <summary>A point or spot light for the GPU, at a position that is already relative to the camera.</summary>
    internal static GpuLight ToGpu(LightKind kind, Vector3 position, Vector3 direction, Vector3 color, float intensity, float range, float innerCone, float outerCone, float sourceRadius = 0f)
    {
        float cosOuter = MathF.Cos(outerCone);
        float cosInner = MathF.Cos(innerCone);
        float scale = 1f / MathF.Max(cosInner - cosOuter, 1e-3f);
        bool spot = kind == LightKind.Spot;
        return new GpuLight
        {
            PositionRadius = new Vector4(position, EffectiveRadius(color, intensity, range)),
            ColorType = new Vector4(color * intensity, spot ? 1f : 0f),
            DirectionCone = new Vector4(direction, cosOuter),
            Spot = new Vector4(scale, -cosOuter * scale, -1f, float.IsFinite(sourceRadius) ? MathF.Max(sourceRadius, 0f) : 0f),
        };
    }

    public void Dispose()
    {
        _device.WaitIdle();
        DisposeTerrain();
        _particles?.Dispose();
        DisposePanels();
        _pool.Dispose();
        _textures.Dispose();
        _geometry.Dispose();
        foreach (IPipelineGroup group in _pipelineGroups)
        {
            group.Dispose();
        }

        _pyramid?.Dispose();
        _pyramid = null;
        foreach (GiVolumeState state in _giStates.Values)
        {
            state.Dispose();
        }

        _pathAccumulation?.Dispose();
        _rayTracing?.Dispose();
        _exposureState.Dispose();
        _histogram.Dispose();
        _debugDraw.Dispose();
        _sky?.Dispose();
        if (_lutImage is not null)
        {
            _device.Bindless.RemoveSampledImage(_lutIndex);
            _lutImage.Dispose();
            _lutImage = null;
            _lutIndex = 0;
            _lutData = null;
        }

        for (int i = 0; i < 2; i++)
        {
            _taaHistory[i]?.Dispose();
            _taaHistory[i] = null;
        }

        _device.Bindless.RemoveSampler(_clampSamplerIndex);
        _clampSampler.Dispose();
        _device.Bindless.RemoveSampler(_linearClampSamplerIndex);
        _linearClampSampler.Dispose();
        _dfg.Dispose();
        foreach (GpuBuffer? buffer in _clusterBounds.Concat(_clusterLights).Concat(_instanceBuffers).Concat(_skinnedVertices).Concat(_drawCountReadback).Concat(_feedbackReadback).Concat(_giReadback).Append(_giSphereIndices))
        {
            buffer?.Dispose();
        }
    }
}
