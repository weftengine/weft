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

public enum DebugView
{
    None = 0,

    /// <summary>Shades each pixel by how many lights its cluster has: blue none, green a few, red many.</summary>
    ClusterLights = 1,

    /// <summary>Shades without the multiple-scattering energy compensation (see <c>Docs/manual/graphics/materials.md</c>): what the single-scattering GGX alone gives, to see how much light the compensation adds (rough metals).</summary>
    SingleScattering = 2,

    /// <summary>Tints each lit pixel by the directional shadow cascade that shadows it (red, green, blue, yellow).</summary>
    ShadowCascades = 3,

    /// <summary>Displays the denoised Ground-Truth Ambient Occlusion buffer on opaque and masked geometry.</summary>
    AmbientOcclusion = 4,
}

/// <summary>The tone mapper that turns the exposed HDR image into the display's range. See <c>Docs/manual/graphics/tone-mapping.md</c>.</summary>
public enum Tonemapper : byte
{
    /// <summary>Gran Turismo 7's operator (Polyphony Digital, MIT): a curve with a convergent shoulder on each channel, with the chroma kept in ICtCp and faded out towards the peak, so bright colors go to white and keep their hue. SDR output, with the display's white at 250 cd/m2.</summary>
    Gt7 = 0,

    /// <summary>The Khronos PBR Neutral tone mapper: colors below the compression point are untouched, so a base color texture shows as it is authored.</summary>
    PbrNeutral = 1,
}

/// <summary>How the camera's exposure is chosen. A byte, which is what <c>PostProcess.ExposureMode</c> (a one-byte component field) holds; <see cref="Auto"/> is 0, so a scene that says nothing gets it.</summary>
public enum ExposureMode : byte
{
    /// <summary>The GPU measures the scene's luminance in a histogram every frame and adapts the exposure to it over time, like an eye. The first frame uses <see cref="RenderSettings.Ev100"/>.</summary>
    Auto = 0,

    /// <summary>The exposure value you set, <see cref="RenderSettings.Ev100"/>.</summary>
    Fixed = 1,

    /// <summary>The exposure value of a physical camera: <see cref="RenderSettings.Aperture"/>, <see cref="RenderSettings.ShutterSeconds"/> and <see cref="RenderSettings.Iso"/>.</summary>
    Camera = 2,
}

/// <summary>Whether the renderer keeps ray tracing's acceleration structures up to date (Docs/engine/graphics/ray-tracing.md). Later steps add the modes that use them.</summary>
public enum RayTracingMode : byte
{
    /// <summary>No acceleration structures are built, and no memory is spent on them.</summary>
    Off = 0,

    /// <summary>Every drawn mesh gets a bottom-level structure (built the first frame it is drawn), and every frame a top-level one over its instances. Nothing in the picture uses them yet. Ignored (with one log line) when the device cannot trace rays.</summary>
    On = 1,
}

public sealed class RenderSettings
{
    /// <summary>The tone mapper. <see cref="Weft.Rendering.Tonemapper.Gt7"/> by default.</summary>
    public Tonemapper Tonemapper { get; set; } = Tonemapper.Gt7;

    /// <summary>How the exposure is chosen; <see cref="ExposureMode.Auto"/> by default, which suits any scene whatever the scale of its lights.</summary>
    public ExposureMode ExposureMode { get; set; } = ExposureMode.Auto;

    /// <summary>The exposure value at ISO 100 for <see cref="ExposureMode.Fixed"/>, and where <see cref="ExposureMode.Auto"/> starts on its first frame. 12 suits an overcast day (EV100 15 is the "sunny 16" day, 5 a lit room).</summary>
    public float Ev100 { get; set; } = 12f;

    /// <summary>The f-number of the physical camera (<see cref="ExposureMode.Camera"/>).</summary>
    public float Aperture { get; set; } = 8f;

    /// <summary>How long the physical camera's shutter is open, in seconds.</summary>
    public float ShutterSeconds { get; set; } = 1f / 125f;

    /// <summary>The physical camera's sensitivity.</summary>
    public float Iso { get; set; } = 100f;

    /// <summary>
    /// The exposure compensation, as a factor: it multiplies the exposure of every mode (2 is one stop brighter, 0.5 one stop darker). The scene's light is photometric (the sun in lux, point and
    /// spot lights in candela), and this is applied after the camera's exposure, so 1 leaves it as the camera chose.
    /// </summary>
    public float Exposure { get; set; } = 1f;

    /// <summary>
    /// A second compensation, on top of <see cref="Exposure"/>, for a tool: the dev overlay's slider sets it. A scene's <c>PostProcess</c> sets <see cref="Exposure"/> every frame and leaves this one alone,
    /// so moving the slider while a scene plays does not fight the scene.
    /// </summary>
    public float DevExposure { get; set; } = 1f;

    /// <summary>The auto-exposure never goes below this EV100 (a dark scene is not brightened beyond it).</summary>
    public float MinEv100 { get; set; } = -6f;

    /// <summary>The auto-exposure never goes above this EV100.</summary>
    public float MaxEv100 { get; set; } = 20f;

    /// <summary>How fast the auto-exposure follows a scene that got brighter, per second: it moves a fraction of <c>1 - e^(-speed * dt)</c> of the way to the target each frame.</summary>
    public float AdaptationSpeedBright { get; set; } = 3f;

    /// <summary>How fast the auto-exposure follows a scene that got darker, per second. The eye adapts to dark slower than to light.</summary>
    public float AdaptationSpeedDark { get; set; } = 1f;

    /// <summary>
    /// How much darker than a mid-gray the auto-exposure leaves a scene whose average luminance is below <see cref="ExposureMath.DarkSceneKnee"/> (10 cd/m2): the stops of darkening it adds per stop the scene is
    /// below it. 0 exposes every scene as a mid-gray like a light meter (a moonlit night looks like a day); the default, <see cref="ExposureMath.DefaultDarkSceneBias"/>, lets a dark scene look dark.
    /// Daylight and lit rooms are above the knee and not changed.
    /// </summary>
    public float AutoDarkSceneBias { get; set; } = ExposureMath.DefaultDarkSceneBias;

    /// <summary>The share of the darkest measured pixels the auto-exposure leaves out of the average (0 to 1).</summary>
    public float AutoLowPercentile { get; set; } = 0.1f;

    /// <summary>The pixels above this share, in brightness, are left out of the average: a few lamps should not darken the whole image.</summary>
    public float AutoHighPercentile { get; set; } = 0.9f;

    /// <summary>The seconds since the previous frame, for the adaptation; null measures it with the clock between calls to <c>Render</c> (tests set it to be repeatable).</summary>
    public float? DeltaTime { get; set; }

    /// <summary>The EV100 of <see cref="ExposureMode.Fixed"/> and <see cref="ExposureMode.Camera"/> (and the start of <see cref="ExposureMode.Auto"/>), before the compensation.</summary>
    public float ManualEv100 => ExposureMode == ExposureMode.Camera ? ExposureMath.Ev100(MathF.Max(Aperture, 0.1f), MathF.Max(ShutterSeconds, 1e-6f), MathF.Max(Iso, 1f)) : Ev100;

    public DebugView Debug { get; set; }

    /// <summary>
    /// What the HDR image is cleared to where nothing is drawn. It is a display-referred color, not a luminance: the exposure does not change it (1 is the brightest the exposure shows without tone mapping). A scene with a
    /// <see cref="SkyEnvironment"/> draws its sky there instead.
    /// </summary>
    public Vector3 SkyColor { get; set; } = new(0.35f, 0.5f, 0.75f);

    /// <summary>Lines and triangles to draw over the lit scene, depth-tested against it; null draws none. The renderer reads it and leaves it alone: whoever fills it clears it for the next frame.</summary>
    public Weft.Core.Graphics.DebugDraw? DebugDraw { get; set; }

    /// <summary>The width of a debug line in pixels.</summary>
    public float DebugLineWidth { get; set; } = 1.5f;

    /// <summary>How visible the part of a debug line is that is behind something: 0 hides it, 1 draws it as strongly as the rest.</summary>
    public float DebugHiddenAlpha { get; set; } = 0.25f;

    /// <summary>Leave out the draws whose bounds are outside the camera's view (opaque and masked ones on the GPU, blended ones on the CPU with SIMD). Turn it off to compare, in tools and tests.</summary>
    public bool CullDraws { get; set; } = true;

    /// <summary>
    /// Leave out the opaque and masked draws that the depth of the frame before already hides (a hierarchical depth pyramid, two phases: the draws it hides are tested again against this frame's depth, so nothing visible is
    /// lost). A dev switch like <see cref="CullDraws"/>, to compare and to measure: on by default, and off whenever <see cref="CullDraws"/> is.
    /// </summary>
    public bool OcclusionCulling { get; set; } = true;

    /// <summary>Whether shadow-casting lights render shadow maps.</summary>
    public bool Shadows { get; set; } = true;

    /// <summary>Resolution (width and height in texels) of each directional shadow cascade.</summary>
    public int ShadowMapSize { get; set; } = 2048;

    /// <summary>Maximum view distance in metres covered by the directional shadow cascades.</summary>
    public float ShadowDistance { get; set; } = 150f;

    /// <summary>Practical Split Scheme blend between uniform (0) and logarithmic (1) cascade spacing.</summary>
    public float ShadowSplitLambda { get; set; } = 0.75f;

    /// <summary>Resolution (width and height in texels) of the local shadow atlas shared by spot and point lights.</summary>
    public int LocalShadowAtlasSize { get; set; } = 2048;

    /// <summary>Tile size in texels allocated per spot light (1 tile) or point light face (6 tiles) in the local atlas.</summary>
    public int LocalShadowTileSize { get; set; } = 512;

    /// <summary>Normal-offset shadow bias in world-space shadow texels to prevent shadow acne on angled surfaces.</summary>
    public float ShadowNormalBias { get; set; } = 1.5f;

    /// <summary>Constant reverse-Z depth bias added to the receiver reference depth when sampling shadow maps.</summary>
    public float ShadowDepthBias { get; set; } = 0.0005f;

    /// <summary>Whether Ground-Truth Ambient Occlusion (GTAO) darkens crevices and contact areas from the depth buffer.</summary>
    public bool Gtao { get; set; }

    /// <summary>World-space sampling radius in metres for GTAO.</summary>
    public float GtaoRadius { get; set; } = 0.75f;

    /// <summary>Exponent controlling GTAO contrast (1 is physically linear).</summary>
    public float GtaoStrength { get; set; } = 1f;

    /// <summary>Whether Temporal Anti-Aliasing (Halton sub-pixel jitter and motion-reprojected history accumulation) is enabled.</summary>
    public bool Taa { get; set; }

    /// <summary>History responsiveness in (0, 1]; higher values converge faster with less temporal smoothing.</summary>
    public float TaaBlendFactor { get; set; } = 0.1f;

    /// <summary>Whether physically based mip-chain bloom is added to bright HDR pixels before tone mapping.</summary>
    public bool Bloom { get; set; }

    /// <summary>
    /// Ray tracing: <see cref="RayTracingMode.On"/> builds the acceleration structures that ray queries trace against, when <see cref="GraphicsDevice.SupportsRayQuery"/>; otherwise this is ignored. It changes nothing in the
    /// picture yet.
    /// </summary>
    public RayTracingMode RayTracing { get; set; } = RayTracingMode.Off;

    /// <summary>
    /// Traces the shadows of the sun and of the lights that cast one with rays (ray queries in the forward pass, against the acceleration structures this builds) instead of rendering shadow maps. Needs
    /// <see cref="GraphicsDevice.SupportsRayQuery"/> and <see cref="Shadows"/>; otherwise it is ignored (with one log line when the device cannot) and the shadow maps are what is drawn. See
    /// <c>Docs/manual/graphics/ray-traced-shadows.md</c>.
    /// </summary>
    public bool RayTracedShadows { get; set; }

    /// <summary>The sun's apparent width in degrees, which sets the softness of its ray-traced shadows (<see cref="RayTracedShadows"/>): 0.53, the real sun, by default; 0 gives hard shadows, and a larger one a softer penumbra.</summary>
    public float SunAngularDiameter { get; set; } = 0.53f;

    /// <summary>The rays traced for each pixel, and each light that shadows it, in a ray-traced shadow (1 to 8; 1 by default). One ray gives a noisy penumbra that temporal anti-aliasing averages over frames; more give a smoother one at their cost.</summary>
    public int RayTracedShadowSamples { get; set; } = 1;

    /// <summary>
    /// Traces the reflections of smooth surfaces with rays (one ray per pixel and frame, in the forward pass, against the acceleration structures this builds) instead of reading the prefiltered environment: what a surface
    /// reflects of the scene, including what is off screen. Needs <see cref="GraphicsDevice.SupportsRayQuery"/>; otherwise it is ignored (with one log line) and the environment is what is reflected. Temporal anti-aliasing
    /// averages the noise of the rough ones. See <c>Docs/manual/graphics/ray-traced-reflections.md</c>.
    /// </summary>
    public bool RayTracedReflections { get; set; }

    /// <summary>The roughness (glTF's, 0 to 1) above which a surface keeps the prefiltered environment instead of a traced reflection: between 0.7 times it and it, the two fade into each other. 0.5 by default.</summary>
    public float RayTracedReflectionsMaxRoughness { get; set; } = 0.5f;

    /// <summary>
    /// Makes the ambient occlusion by tracing rays instead of marching the depth buffer (<see cref="Gtao"/>): the occlusion of what is off screen or thinner than a pixel is found as well. It uses <see cref="GtaoRadius"/>
    /// as the rays' length and <see cref="GtaoStrength"/>, and runs whatever <see cref="Gtao"/> is; GTAO's denoise follows. Needs <see cref="GraphicsDevice.SupportsRayQuery"/>; otherwise it is ignored (with one log line)
    /// and GTAO is what runs, if it is on. See <c>Docs/manual/graphics/ray-traced-reflections.md</c>.
    /// </summary>
    public bool RayTracedAo { get; set; }

    /// <summary>The rays per pixel and frame of the ray-traced ambient occlusion (1 to 8; 1 by default). One ray is noisy, and temporal anti-aliasing and the denoise average it.</summary>
    public int RayTracedAoRays { get; set; } = 1;

    /// <summary>
    /// The reference path tracer: the frame is made by tracing paths of light through the scene (progressive, with the engine's own BSDF) instead of by the raster passes, and a still camera converges to the
    /// picture the scene's light makes. For ground truth and screenshots; see <c>Docs/manual/graphics/path-tracer.md</c>. It replaces the depth prepass, the culling, the shadows, GTAO, the forward pass, TAA and the sky
    /// draw; the exposure, bloom, tone mapping, debug draw and UI follow as always. Needs <see cref="GraphicsDevice.SupportsRayQuery"/>; otherwise it is ignored (with one log line) and the frame is drawn as usual.
    /// </summary>
    public bool PathTracing { get; set; }

    /// <summary>The scatterings a path of the path tracer may have after the camera's ray: 1 is direct light alone, more add the light that bounces. 8 by default.</summary>
    public int PathTracerMaxBounces { get; set; } = 8;

    /// <summary>The samples per pixel the path tracer accumulates: once the sum has them it stops adding (the image stays as it is until something changes it). 4096 by default.</summary>
    public int PathTracerSamples { get; set; } = 4096;

    /// <summary>
    /// The largest luminance, as the frame is exposed (1 is the brightest the exposure shows), one path tracer sample may bring to a pixel: a brighter one (a firefly, from a rare path with a bright light at its end) is
    /// brought down to it. 0, the default, is no limit, which is what a ground truth wants (the mean is then exact, and the noise is not hidden); a limit biases the picture darker where light is concentrated.
    /// </summary>
    public float PathTracerClamp { get; set; }

    /// <summary>For tests: no direct light sampling, the sun is found by the BSDF's samples alone.</summary>
    internal bool PathTracerBsdfOnly { get; set; }

    /// <summary>
    /// The global illumination: <see cref="GiMode.Ddgi"/> (the default) lets the scene's <see cref="GiVolume"/>s give the diffuse ambient light of the surfaces inside them, from probes that trace rays every frame. It has an effect
    /// only when the scene has a volume and <see cref="GraphicsDevice.SupportsRayQuery"/>; otherwise it is ignored (with one log line when a volume is there and the device cannot), the ambient light is the environment's, and no
    /// pass runs. See <c>Docs/manual/graphics/global-illumination.md</c>.
    /// </summary>
    public GiMode Gi { get; set; } = GiMode.Ddgi;

    /// <summary>
    /// How many probes the active volumes update in a frame, 1 to 8192 (4096 by default). Volumes with more probes than this are updated round-robin, the same share of each in every frame: a probe is updated once in
    /// <c>ceil(probes / budget)</c> frames. Each probe traces its volume's <see cref="GiVolume.RaysPerProbe"/> rays, so this is also the cost.
    /// </summary>
    public int GiProbesPerFrame { get; set; } = 4096;

    /// <summary>Linear multiplier for the upsampled bloom contribution added before tone mapping.</summary>
    public float BloomIntensity { get; set; } = 0.04f;

    /// <summary>Luminance threshold above which pixels contribute to bloom (0 disables thresholding).</summary>
    public float BloomThreshold { get; set; } = 1f;

    /// <summary>Width of the soft transition knee around <see cref="BloomThreshold"/> in [0, 1].</summary>
    public float BloomSoftKnee { get; set; } = 0.5f;
}

/// <summary>Where the final image goes: the window's image, an offscreen one that is read back, or one that is drawn as a texture afterwards (an editor's viewport).</summary>
public readonly struct RenderTarget
{
    private RenderTarget(Backbuffer? backbuffer, GpuImage? image, bool sampled = false, uint sampledIndex = 0)
    {
        Backbuffer = backbuffer;
        Image = image;
        Sampled = sampled;
        SampledIndex = sampledIndex;
    }

    /// <summary>The image is left ready to be sampled (<see cref="ImageState.ShaderRead"/>), not ready to be copied.</summary>
    internal bool Sampled { get; }

    /// <summary>The image's bindless index, for a target that is sampled afterwards.</summary>
    internal uint SampledIndex { get; }

    internal Backbuffer? Backbuffer { get; }

    internal GpuImage? Image { get; }

    public uint Width => Backbuffer?.Width ?? Image!.Width;

    public uint Height => Backbuffer?.Height ?? Image!.Height;

    public PixelFormat Format => Backbuffer?.Format ?? Image!.Format;

    public static RenderTarget Window(Backbuffer backbuffer) => new(backbuffer, null);

    /// <summary>An offscreen image with <see cref="ImageUsage.ColorAttachment"/>; it is left in <see cref="ImageState.TransferSource"/> for readback.</summary>
    public static RenderTarget Offscreen(GpuImage image) => new(null, image);

    /// <summary>
    /// An offscreen image with <see cref="ImageUsage.ColorAttachment"/> and <see cref="ImageUsage.Sampled"/>, drawn as a texture afterwards (the editor shows the world in a panel): it is left in
    /// <see cref="ImageState.ShaderRead"/>, so a later graph of the same frame, such as the ImGui pass, samples it through <paramref name="sampledIndex"/> (its bindless index) with no barrier of its own.
    /// </summary>
    public static RenderTarget Texture(GpuImage image, uint sampledIndex) => new(null, image, sampled: true, sampledIndex);
}

/// <summary>Something drawn over the finished image: the dev overlay. It adds its own pass to the frame's graph.</summary>
public interface IRenderOverlay
{
    /// <summary>Adds the passes that draw onto <paramref name="output"/>, which holds the tone-mapped image by now and is left as it is.</summary>
    void AddPasses(RenderGraph graph, ImageHandle output, Frame frame);
}

/// <summary>
/// What a frame drew. <c>Draws</c> counts draw calls of the opaque, masked and blended draws that were seen (a surviving opaque or masked instance twice: depth prepass and forward pass); <c>Culled</c> the instances left out;
/// <c>ShadowDraws</c> the draws made into shadow maps: every instance that survived a cascade's culling counts once for the cascade, and once for each of the shadow tiles of a local light whose sphere it touches (a point light has six).
/// <c>Draws</c>, <c>Culled</c>, <c>ShadowDraws</c> and <c>Occluded</c> come from the GPU's culling and are those of an earlier frame (<see cref="SceneRenderer.LastStats"/>).
/// <c>Occluded</c> is the opaque and masked instances inside the view that the depth hid and no draw was made for (<c>Culled</c> counts those outside it). <c>Textures</c> is the texture streamer's state (see <see cref="SceneRenderer.TextureStats"/>) and <c>Models</c> the model library's, when the frame was drawn from a <see cref="RenderWorld"/> (see <see cref="ModelLibrary.Stats"/>).
/// <c>PathTracerSamples</c> is the samples per pixel the path tracer's sum holds after the frame (0 for a frame the raster passes drew). <c>Gi</c> is what the light probes did (all zero without volumes).
/// </summary>
public sealed record RenderStats(int Draws, int Lights, int ClustersBuilt, int PassesRun, int Culled = 0, int ShadowDraws = 0, int Occluded = 0, TextureStreamStats Textures = default, ModelLibraryStats Models = default, int PathTracerSamples = 0, GiStats Gi = default);

/// <summary>
/// The Forward+ renderer. Every frame it builds a render graph: a GPU culling pass that lists the opaque and masked draws (frustum and, from the second frame, occlusion by a depth pyramid)
/// for the camera and the shadow views, the shadow passes, a depth prepass, a light-culling compute pass over the 16 x 9 x 24 cluster grid,
/// the PBR forward pass (opaque and alpha-masked, the sky of a <see cref="SkyEnvironment"/>, then blended draws far to near), and a tone-mapping pass into the target.
/// </summary>
public sealed unsafe partial class SceneRenderer : IDisposable
{
    private const int MaxLights = 1024;

    private readonly GraphicsDevice _device;
    private readonly SceneGather _gather = new();
    private readonly List<Draw> _allDraws = [];
    private readonly List<Draw> _blendDraws = [];
    private readonly TransientPool _pool;
    private readonly ShaderLibrary _shaders;
    private readonly ReloadablePipelines<ClusterPipelines> _clusters;
    private readonly ReloadablePipelines<CullPipelines> _cull;
    private readonly ReloadablePipelines<DepthPipelines> _depth;
    private readonly ReloadablePipelines<DepthPipelines> _shadow;
    private readonly ReloadablePipelines<ForwardPipelines> _forward;
    private readonly CustomShaderCache _customShaders;
    private readonly ReloadablePipelines<TonemapPipelines> _tonemap;
    private readonly ReloadablePipelines<ExposurePipelines> _exposure;
    private readonly ReloadablePipelines<GtaoPipelines> _gtao;
    private readonly ReloadablePipelines<TaaPipelines> _taa;
    private readonly ReloadablePipelines<BloomPipelines> _bloom;
    private readonly ReloadablePipelines<SkinningPipelines> _skinning;
    private readonly ReloadablePipelines<TlasPipelines>? _tlasInstances; // only on a device that can trace rays
    private RayTracingScene? _rayTracing;                                // made the first frame that asks for ray tracing
    private ReloadablePipelines<ForwardPipelines>? _forwardRt;           // the forward pass that traces rays (shadows, reflections): made the first frame that asks for it, on a device that can trace rays
    private bool _forwardRtFailed;
    private ReloadablePipelines<RtAoPipelines>? _rtAo;                   // the ray-traced ambient occlusion: made the first frame that asks for it, on a device that can trace rays
    private bool _rtAoFailed;
    private RayTracingStats _rayTracingStats;
    private bool _warnedNoRayQuery;
    private readonly ReloadablePipelines<DebugPipelines> _debugPipelines;
    private readonly DebugDrawRenderer _debugDraw;
    private readonly HashSet<PixelFormat> _targetFormats = [];
    private readonly DfgLut _dfg;
    private SkyRenderer? _sky; // made the first time a frame has a SkyEnvironment
    private readonly GpuSampler _clampSampler;
    private readonly uint _clampSamplerIndex;
    private readonly GpuSampler _linearClampSampler;
    private readonly uint _linearClampSamplerIndex;
    private readonly GpuBuffer?[] _clusterBounds;
    private readonly GpuBuffer?[] _clusterLights;
    private readonly Vector4[] _clusterKeys;
    private readonly GpuBuffer?[] _instanceBuffers;
    private readonly DeviceShared<GeometryPool> _geometry;
    private readonly DeviceShared<TextureStreamer> _textures;
    private readonly Dictionary<CustomPipelines, uint> _customBuckets = new(ReferenceEqualityComparer.Instance);
    private readonly List<CustomPipelines> _customByNumber = [];
    private readonly DrawRanges _ranges = new();
    private readonly GpuBuffer?[] _drawCountReadback;
    private readonly FrameCounts[] _pendingCounts;
    private readonly GpuBuffer?[] _feedbackReadback;
    private readonly int[] _feedbackPending;
    private int _lastFeedbackSlot = -1;
    private int _lastFeedbackCount;
    private uint _feedbackFrame;
    private readonly int[]?[] _viewWeights;
    private readonly List<GpuCullView> _cullViews = [];
    private readonly List<int> _viewOfTile = [];
    private DrawCounts _publishedCounts;
    private FrameCounts _lastCounts;
    private int _lastSlot = -1;
    private readonly GpuBuffer?[] _skinnedVertices;
    private readonly List<SkinDispatch> _skinDispatches = [];
    private readonly TaaHistoryBuffer?[] _taaHistory = new TaaHistoryBuffer?[2];
    private uint _taaWidth;
    private uint _taaHeight;
    private int _taaWriteIndex;
    private bool _taaHistoryValid;
    private int _taaFrameIndex;
    private Double3 _prevCameraPosition;
    private Matrix4x4 _prevUnjitteredViewProj = Matrix4x4.Identity;

    // The depth pyramid of the last frame that culled with occlusion, and the camera it was seen from: what the next frame's first phase tests against (valid while the image keeps its size and every frame builds it).
    private DepthPyramid? _pyramid;
    private bool _pyramidValid;
    private Double3 _pyramidCameraPosition;
    private Matrix4x4 _pyramidViewProj = Matrix4x4.Identity;
    private readonly ReloadablePipelines<HizPipelines> _hiz;

    // The auto-exposure's state lives on the GPU between frames: the adapted exposure (read by the next frame's forward pass) and the luminance histogram (cleared by the pass that reads it).
    private readonly GpuBuffer _exposureState;
    private readonly GpuBuffer _histogram;
    private bool _exposureValid;
    private long _lastExposureTicks;
    private BoxSet _boxes = new(0); // the blended draws' boxes, which the CPU culls
    private byte[] _visible = [];

    // Each group is the pipelines of one shader module (the clusters of two), so a change to a shader rebuilds only the pipelines that use it. [Indexed by double sided: 0 culls back faces, 1 does not.]
    private sealed record ClusterPipelines(Pipeline Build, Pipeline Cull);

    private sealed record CullPipelines(Pipeline Cull, Pipeline Occluded);

    private sealed record HizPipelines(Pipeline FromDepth, Pipeline Downsample);

    /// <summary>The depth pyramid (<c>hiz.slang</c>): an image with a mip chain down to one texel, kept from one frame to the next. Its state is where the last frame left it.</summary>
    private sealed class DepthPyramid : IDisposable
    {
        private readonly GraphicsDevice _device;

        public DepthPyramid(GraphicsDevice device, uint depthWidth, uint depthHeight)
        {
            _device = device;
            DepthWidth = depthWidth;
            DepthHeight = depthHeight;
            (Width, Height) = OcclusionMath.FirstLevelSize(depthWidth, depthHeight);
            Image = device.CreateImage(new ImageDescription(PixelFormat.R32Sfloat, Width, Height, ImageUsage.Sampled | ImageUsage.Storage, MipLevels: OcclusionMath.LevelCount(Width, Height)), "Depth pyramid");
            SampledIndex = device.Bindless.AddSampledImage(Image);

            // A view of all the levels cannot be written; a pyramid of one level is its own view.
            StorageIndex = Levels == 1 ? device.Bindless.AddStorageImage(Image.View) : 0;
        }

        public GpuImage Image { get; }

        public uint SampledIndex { get; }

        public uint StorageIndex { get; }

        /// <summary>The size of the depth image it is made from.</summary>
        public uint DepthWidth { get; }
        public uint DepthHeight { get; }

        /// <summary>The size of its first level.</summary>
        public uint Width { get; }
        public uint Height { get; }

        public uint Levels => Image.Description.MipLevels;

        public ImageState State { get; set; } = ImageState.Undefined;

        public void Dispose()
        {
            if (StorageIndex != 0)
            {
                _device.Bindless.RemoveStorageImage(StorageIndex);
            }

            _device.Bindless.RemoveSampledImage(SampledIndex);
            Image.Dispose();
        }
    }

    /// <summary>The buffers the cull passes made and the draw passes read, and what a later pass needs of the first.</summary>
    private readonly record struct CullHandles(BufferHandle Commands, BufferHandle Counts, BufferHandle Marks, ulong RangeTable, GpuBuffer Readback, int CounterCount, int Views, int Instances);

    /// <summary>What a frame does about occlusion culling (<see cref="RenderSettings.OcclusionCulling"/>).</summary>
    private readonly record struct OcclusionPlan(DepthPyramid? Pyramid, bool TwoPhases, Matrix4x4 PreviousViewProj, Vector3 CameraDelta, Matrix4x4 ViewProj, float Near);

    /// <summary>What the GPU's counters of a frame come to (<see cref="RenderStats.Draws"/>, <see cref="RenderStats.Culled"/> and <see cref="RenderStats.ShadowDraws"/>).</summary>
    private readonly record struct DrawCounts(int Draws, int Culled, int ShadowDraws, int Occluded);

    /// <summary>What a frame counted on the CPU, which its readback of the GPU's counts completes into <see cref="RenderStats"/> once the frame is done.</summary>
    private struct FrameCounts
    {
        /// <summary>Whether the frame had a second phase of occlusion culling: its view (the one after the others) and the count of what stayed hidden are in the readback.</summary>
        public bool TwoPhases;

        /// <summary>The frame's cull ranges and views (the counters its readback holds: a counter for each range in each view), and the instances in the ranges: what the GPU culled or kept.</summary>
        public int Ranges;
        public int Views;
        public int Ranged;

        /// <summary>By view: how many draws into shadow maps a command of the view stands for (the camera's view 0: none; a cascade's: one; a local light's: one for each of its tiles, which all draw what the light's view lists).</summary>
        public int[]? ViewWeights;

        /// <summary>The blended draws the CPU drew, and left out.</summary>
        public int BlendDrawn;
        public int BlendCulled;
        public bool Valid;
    }

    /// <summary>The debug lines (depth-tested, and a faint pass without the test for what is hidden) and triangles.</summary>
    /// <summary>The auto-exposure's two compute passes: the luminance histogram of the HDR image, and the exposure it leads to.</summary>
    private sealed record ExposurePipelines(Pipeline Histogram, Pipeline Resolve);

    private sealed record GtaoPipelines(Pipeline Compute, Pipeline Denoise);

    private sealed record RtAoPipelines(Pipeline Compute);

    private sealed record TaaPipelines(Pipeline Resolve);

    private sealed record BloomPipelines(Pipeline Downsample, Pipeline Upsample);
    private sealed record SkinningPipelines(Pipeline SkinVertices);
    private sealed record TlasPipelines(Pipeline Instances);
    private readonly record struct SkinDispatch(ulong SourceVertices, ulong SkinVertices, ulong JointMatrices, ulong OutputVertices, uint SourceOffset, uint OutputOffset, uint VertexCount, uint JointCount);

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

    private sealed record DebugPipelines(Pipeline Lines, Pipeline HiddenLines, Pipeline Triangles);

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
        _viewWeights = new int[framesInFlight][];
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
            return new DebugPipelines(Make("lineVs", "Debug lines", true), Make("lineVs", "Debug lines (hidden)", false), Make("triangleVs", "Debug triangles", true));
        });

        // The tone mapping pass reads the HDR image 1:1 (it has the output's size, each pixel samples its own texel's centre), so the nearest texel is exactly what linear filtering would give,
        // except that a linear filter also multiplies the neighbours by a weight of zero: an infinite pixel would make that 0 * Inf = NaN on a GPU that does not skip zero weights, and blacken the pixel beside it.
        _clampSampler = device.CreateSampler(SamplerDescription.NearestClamp, "HDR sampler");
        _clampSamplerIndex = device.Bindless.AddSampler(_clampSampler);
        _linearClampSampler = device.CreateSampler(SamplerDescription.LinearClamp, "Post-process sampler");
        _linearClampSamplerIndex = device.Bindless.AddSampler(_linearClampSampler);

    }

    /// <summary>The library the shaders come from: its <see cref="ShaderLibrary.Errors"/> are what the dev overlay shows when a shader edit does not compile.</summary>
    public ShaderLibrary Shaders => _shaders;

    /// <summary>How many times each group of pipelines has been rebuilt after a shader change.</summary>
    /// <summary>The sky's resources, for tests; null until a frame has had a <see cref="SkyEnvironment"/>.</summary>
    internal SkyRenderer? Sky => _sky;

    internal (int Clusters, int Depth, int Forward, int Tonemap) ShaderRebuilds => (_clusters.Rebuilds, _depth.Rebuilds, _forward.Rebuilds, _tonemap.Rebuilds);

    /// <summary>Waits for the rebuilds in progress (tests); the next <see cref="Render"/> then uses them.</summary>
    internal void WaitForShaderRebuilds()
    {
        _clusters.WaitForPending();
        _cull.WaitForPending();
        _hiz.WaitForPending();
        _depth.WaitForPending();
        _shadow.WaitForPending();
        _forward.WaitForPending();
        _forwardRt?.WaitForPending();
        _rtAo?.WaitForPending();
        _gi?.WaitForPending();
        _pathTracer?.WaitForPending();
        _customShaders.WaitForPending();
        _tonemap.WaitForPending();
        _exposure.WaitForPending();
        _gtao.WaitForPending();
        _taa.WaitForPending();
        _bloom.WaitForPending();
        _skinning.WaitForPending();
        _tlasInstances?.WaitForPending();
        _debugPipelines.WaitForPending();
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

    /// <summary>
    /// Whether the depth and forward passes take the number of draws of a range of commands from the GPU (<c>DrawIndexedIndirectCount</c>); without, they draw the range's whole capacity, whose unused commands
    /// have an instance count of 0 (the cull pass's clearing makes them so). On when the device supports it; a test turns it off to run the fallback Metal uses.
    /// </summary>
    internal bool UseDrawIndirectCount { get; set; }

    /// <summary>
    /// Which pixels record the texture feedback (see <c>forward.slang</c>): a pixel does when its hash (of its position and the frame's number) has none of these bits set, so 15 is one pixel in 16, and 0 is every pixel
    /// (what the tests use to compare with a reference).
    /// </summary>
    internal uint FeedbackPixelMask { get; set; } = 15;

    /// <summary>
    /// What the feedback buffer of the frame rendered last held (a level for each stream id, <see cref="TextureStreamPolicy.NoFeedback"/> for a texture nothing sampled); waits for the GPU to finish it, like
    /// <see cref="ReadExactStats"/>. Null when that frame gathered no feedback. For tests.
    /// </summary>
    internal uint[]? ReadExactFeedback()
    {
        if (_lastFeedbackSlot < 0 || _lastFeedbackCount == 0)
        {
            return null;
        }

        _device.WaitIdle();
        byte[] bytes = _feedbackReadback[_lastFeedbackSlot]!.Read(0, _lastFeedbackCount * sizeof(uint));
        var values = new uint[_lastFeedbackCount];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    /// <summary>The statistics of the frame rendered last, all of them exact: waits for the GPU to finish it (a stall: for tests and tools, not for a frame loop). Null before the first frame.</summary>
    internal RenderStats? ReadExactStats()
    {
        if (_lastSlot < 0)
        {
            return null;
        }

        _device.WaitIdle();
        FrameCounts counts = _lastCounts;
        DrawCounts exact = CompleteDrawCounts(_lastSlot, counts);
        return LastStats! with { Draws = exact.Draws, Culled = exact.Culled, ShadowDraws = exact.ShadowDraws, Occluded = exact.Occluded };
    }

    /// <summary>
    /// The views the cull pass of the frame rendered last tested against (the camera's first, then the sun's cascades, then each shadow-casting light's), and for each how many instances it listed (waits for the GPU, like
    /// <see cref="ReadExactStats"/>); empty before a frame with opaque or masked instances. For tests.
    /// </summary>
    internal (GpuCullView[] Views, int[] Survivors) ReadExactViewCounts()
    {
        if (_lastSlot < 0 || _lastCounts.Ranges == 0)
        {
            return ([], []);
        }

        _device.WaitIdle();
        FrameCounts counts = _lastCounts;
        byte[] bytes = _drawCountReadback[_lastSlot]!.Read(0, counts.Views * counts.Ranges * sizeof(uint));
        var survivors = new int[counts.Views];
        for (int view = 0; view < counts.Views; view++)
        {
            for (int i = 0; i < counts.Ranges; i++)
            {
                survivors[view] += (int)BitConverter.ToUInt32(bytes, ((view * counts.Ranges) + i) * sizeof(uint));
            }
        }

        return (_cullViews.ToArray(), survivors);
    }

    /// <summary>
    /// The depth pyramid the last frame left (waits for the GPU, like <see cref="ReadExactStats"/>), its levels from the first one down, and the size of the first; null when no frame made one (occlusion culling was off,
    /// or nothing was drawn). For tests.
    /// </summary>
    internal (float[][] Levels, uint Width, uint Height)? ReadDepthPyramid()
    {
        if (_pyramid is not { } pyramid || !_pyramidValid)
        {
            return null;
        }

        _device.WaitIdle();
        var levels = new float[pyramid.Levels][];
        for (uint level = 0; level < pyramid.Levels; level++)
        {
            byte[] bytes = _device.ReadImage(pyramid.Image, ImageState.ShaderRead, level);
            levels[level] = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, levels[level], 0, bytes.Length);
        }

        return (levels, pyramid.Width, pyramid.Height);
    }

    /// <summary>The cluster light lists the GPU wrote for a frame slot: per cluster the light count, then the light indices. For tests and the dev overlay's statistics.</summary>
    internal uint[] ReadClusterLights(int slot)
    {
        GpuBuffer lists = _clusterLights[slot] ?? throw new InvalidOperationException("That frame slot has not rendered yet.");
        byte[] bytes = _device.ReadBuffer(lists, 0, (int)lists.Size);
        uint[] result = new uint[bytes.Length / sizeof(uint)];
        Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
        return result;
    }

    /// <summary>The auto-exposure's state as the GPU left it: the exposure factor (without compensation), the adapted EV100 and the scene's average luminance in cd/m2. For tests; the renderer itself never reads it back.</summary>
    internal (float Scale, float Ev100, float AverageLuminance) ReadExposureState()
    {
        byte[] bytes = _device.ReadBuffer(_exposureState, 0, 4 * sizeof(float));
        return (BitConverter.ToSingle(bytes, 0), BitConverter.ToSingle(bytes, 4), BitConverter.ToSingle(bytes, 8));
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

    /// <summary>How the last frame's opaque and masked instances were laid out in the cull pass's commands, for tests.</summary>
    internal DrawRanges DrawRangeLayout => _ranges;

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
        CustomShader? custom = shader is { Source: not null } or { Precompiled: true } ? _customShaders.Acquire(new MaterialShaderSource(shader.Path, shader.Source), material.AlphaMode == AlphaMode.Mask) : null;
        try
        {
            var resource = new GpuMaterialResource(_device, material, textures, TextureQuality, custom, StreamerForNewTextures);
            if (waitForShader)
            {
                custom?.WaitUntilBuilt();
            }

            return resource;
        }
        catch
        {
            custom?.Release();
            throw;
        }
    }

    /// <summary>Records a frame of <paramref name="scene"/> seen by <paramref name="camera"/> into <paramref name="frame"/>, ending with the image in <paramref name="target"/>.</summary>
    public void Render(Frame frame, RenderScene scene, Camera camera, in RenderTarget target, RenderSettings? settings = null, IRenderOverlay? overlay = null) =>
        RenderSource(frame, scene, camera, target, settings, overlay);

    /// <summary>Records a frame of the entities of <paramref name="world"/> (their models and lights) seen by <paramref name="camera"/>.</summary>
    public void Render(Frame frame, RenderWorld world, Camera camera, in RenderTarget target, RenderSettings? settings = null, IRenderOverlay? overlay = null) =>
        RenderSource(frame, world, camera, target, settings, overlay);

    /// <summary>The instance buffer of a frame slot, big enough for <paramref name="count"/> instances. A buffer that is too small goes to <paramref name="frame"/> to be freed when the GPU is done with it.</summary>
    private GpuBuffer InstanceBuffer(Frame frame, int slot, int count)
    {
        ulong needed = (ulong)Math.Max(1, count) * (ulong)sizeof(GpuInstance);
        GpuBuffer? buffer = _instanceBuffers[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            ulong grown = buffer is null ? 0 : buffer.Size + (buffer.Size / 2);
            buffer = _instanceBuffers[slot] = _device.CreateBuffer(Math.Max(needed, Math.Max(grown, 256UL * (ulong)sizeof(GpuInstance))), BufferUsage.Storage, MemoryKind.Upload, $"Instances {slot}");
        }

        return buffer;
    }

    private GpuBuffer SkinnedVertexBuffer(Frame frame, int slot, uint vertexCount)
    {
        ulong needed = (ulong)Math.Max(1u, vertexCount) * 56UL;
        GpuBuffer? buffer = _skinnedVertices[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            ulong grown = buffer is null ? 0 : buffer.Size + (buffer.Size / 2);
            buffer = _skinnedVertices[slot] = _device.CreateBuffer(Math.Max(needed, Math.Max(grown, 1024UL * 56UL)), BufferUsage.Storage | BufferUsage.AccelerationStructureInput, MemoryKind.DeviceLocal, $"Skinned vertices {slot}");
        }

        return buffer;
    }

    private static readonly ProfilerSite s_renderZone = Profiler.Site("Render scene");
    private static readonly ProfilerSite s_gatherZone = Profiler.Site("Gather render world");
    private static readonly ProfilerSite s_instancesZone = Profiler.Site("Build instances");
    private static readonly ProfilerSite s_cullZone = Profiler.Site("Cull blended draws");
    private static readonly ProfilerSite s_layoutZone = Profiler.Site("Lay out draw commands");
    private static readonly ProfilerPlot s_drawsPlot = Profiler.PlotName("Draws");
    private static readonly ProfilerPlot s_culledPlot = Profiler.PlotName("Culled draws");
    private static readonly ProfilerPlot s_lightsPlot = Profiler.PlotName("Lights");

    /// <summary>Records a frame of any source of placements (tests make their own).</summary>
    internal void RenderSource(Frame frame, IRenderSource source, Camera camera, in RenderTarget target, RenderSettings? settings, IRenderOverlay? overlay)
    {
        using ProfilerZone renderZone = Profiler.Zone(s_renderZone);
        settings ??= new RenderSettings();

        // Pipelines rebuilt since the last frame (a shader changed) replace the old ones here, never in the middle of a frame.
        _clusters.Apply(frame);
        _cull.Apply(frame);
        _hiz.Apply(frame);
        _depth.Apply(frame);
        _shadow.Apply(frame);
        _forward.Apply(frame);
        _forwardRt?.Apply(frame);
        _rtAo?.Apply(frame);
        _gi?.Apply(frame);
        _pathTracer?.Apply(frame);
        _customShaders.Apply(frame);
        _tonemap.Apply(frame);
        _exposure.Apply(frame);
        _gtao.Apply(frame);
        _taa.Apply(frame);
        _bloom.Apply(frame);
        _skinning.Apply(frame);
        _tlasInstances?.Apply(frame);
        _debugPipelines.Apply(frame);
        _sky?.ApplyShaderChanges(frame);

        uint width = target.Width;
        uint height = target.Height;
        PixelFormat targetFormat = target.Format;
        int slot = frame.SlotIndex;

        // The frame that used this slot before has finished (the frame waited for it): its GPU counts are in the slot's readback buffer.
        if (_pendingCounts[slot].Valid)
        {
            _publishedCounts = CompleteDrawCounts(slot, _pendingCounts[slot]);
            _pendingCounts[slot].Valid = false;
        }

        // The frame that used this slot before has finished: what its forward pass saw of the streamed textures is in the slot's feedback readback buffer, and goes to the streamer before it pumps.
        if (_feedbackPending[slot] > 0)
        {
            int count = _feedbackPending[slot];
            _feedbackPending[slot] = 0;
            if (TextureStreaming)
            {
                byte[] bytes = _feedbackReadback[slot]!.Read(0, count * sizeof(uint));
                _textures.Value.ApplyFeedback(MemoryMarshal.Cast<byte, uint>(bytes));
            }
        }

        // The renderer works relative to the camera: the view has no translation, and the instances and lights below are offsets from it.
        Matrix4x4 view = camera.View;
        Matrix4x4 unjitteredProjection = camera.Projection(width / (float)height);
        // The path tracer makes the frame instead of the raster passes (it needs ray queries, and its pipeline): no TAA, no depth, no shadow maps, no clusters.
        bool pathTracing = settings.PathTracing && _device.SupportsRayQuery && EnsurePathTracerPipelines();
        bool enableTaa = settings.Taa && !pathTracing && width >= 1 && height >= 1;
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

        ProfilerZone gatherZone = Profiler.Zone(s_gatherZone);
        _gather.Clear();
        source.Gather(_gather, camera.Position);
        gatherZone.Dispose();
        foreach (IDisposable retired in _gather.Retired)
        {
            frame.Defer(retired); // a model the library gave back: the frames in flight that may draw it have finished when this one has
        }

        _gather.Retired.Clear();
        List<Placement> placements = _gather.Placements;

        // What the placements can show of the streamed textures, and the levels that were read for them: recorded now, before any pass uses the textures.
        if (TextureStreaming)
        {
            TextureStreamer textureStreamer = _textures.Value;
            TextureDemand.Request(textureStreamer, placements, _gather.SlotOverrides, camera, width, height);
            textureStreamer.Pump(frame);
        }

        // One instance per mesh instance of every placement, written with its translation relative to the camera (the difference of the double positions is taken first, so a model
        // 10 000 km from the world's origin is as precise as one at it). Their boxes, in the same camera-relative space, are what culling tests.
        int instanceCount = 0;
        foreach (Placement placement in placements)
        {
            instanceCount += placement.Model.Nodes.Length;
        }

        // Ray tracing keeps a bottom-level acceleration structure for every mesh drawn and a top-level one for the frame's instances; ignored (once, with a log line) on a device that cannot trace rays.
        // Global illumination asks for the structures when there is a volume to light with them (without one it costs nothing: the setting is on by default).
        bool asksForGi = settings.Gi == GiMode.Ddgi && !pathTracing && _gather.GiVolumes.Exists(static v => !v.Volume.Disabled);
        bool asksForRayTracing = settings.RayTracing == RayTracingMode.On || settings.RayTracedShadows || settings.RayTracedReflections || settings.RayTracedAo || settings.PathTracing || asksForGi;
        bool rayTracing = asksForRayTracing && _device.SupportsRayQuery;
        if (asksForRayTracing && !_device.SupportsRayQuery && !_warnedNoRayQuery)
        {
            _warnedNoRayQuery = true;
            var asked = new List<string>(6);
            if (settings.RayTracing == RayTracingMode.On)
            {
                asked.Add("RayTracing");
            }

            if (settings.RayTracedShadows)
            {
                asked.Add("RayTracedShadows");
            }

            if (settings.RayTracedReflections)
            {
                asked.Add("RayTracedReflections");
            }

            if (settings.RayTracedAo)
            {
                asked.Add("RayTracedAo");
            }

            if (settings.PathTracing)
            {
                asked.Add("PathTracing");
            }

            if (asksForGi)
            {
                asked.Add("Gi (the scene has a GiVolume)");
            }

            string named = (asked.Count == 1 ? asked[0] : string.Join(", ", asked.Take(asked.Count - 1)) + " and " + asked[^1]) + (asked.Count == 1 ? " is" : " are");
            Log.Warn("Rendering", $"Ray tracing: {named} on in the render settings, but {_device.Name} cannot trace rays (no acceleration structures and ray queries): the setting is ignored.");
        }

        // Ray-traced shadows replace the shadow maps (the sun's cascades and the local lights' atlas) for the frames that have the structures and the variant of the forward pass that traces them.
        // The forward pass that traces rays is drawn for the shadows, for the reflections, or for both: one variant of its shader, which each feature switches in the frame's data.
        bool rayShadows = rayTracing && !pathTracing && settings.RayTracedShadows && settings.Shadows && instanceCount > 0;
        bool rayReflections = rayTracing && !pathTracing && settings.RayTracedReflections && instanceCount > 0;
        bool rayForward = (rayShadows || rayReflections) && EnsureRayForwardPipelines();
        rayShadows &= rayForward;
        rayReflections &= rayForward;
        LastFrameUsedRayForward = rayForward;

        if (rayTracing)
        {
            _rayTracing ??= new RayTracingScene(_device, _instanceBuffers.Length);
            _rayTracing.BeginFrame();
        }
        else if (_rayTracing is { HasStructures: true })
        {
            _rayTracing.Release(frame); // turned off: the top-level structures go; a model's own bottom-level ones go with the model
        }

        // Global illumination: the volumes' probes are traced and blended into their atlases before the forward pass, which reads them. Without the structures (or a volume) nothing is made and the atlases are let go.
        GiFramePlan? giPlan = null;
        bool gi = asksForGi && rayTracing && instanceCount > 0 && EnsureGiPipelines();
        if (gi)
        {
            giPlan = PlanGi(frame, settings, camera.Position);
        }
        else
        {
            ReleaseGi(frame);
        }

        LastFrameUsedGi = gi;

        int rayTracingActive = 0;
        var pathHash = new PathTraceHash();
        if (!pathTracing)
        {
            ReleasePathTracer(frame);   // the setting is off (or the device cannot): no sum is kept
        }

        ProfilerZone instancesZone = Profiler.Zone(s_instancesZone);
        GpuBuffer instances = InstanceBuffer(frame, slot, instanceCount);
        var destination = (GpuInstance*)instances.Mapped;
        List<Draw> all = _allDraws;
        all.Clear();
        _blendDraws.Clear();
        _ranges.Clear();
        _customBuckets.Clear();
        _customByNumber.Clear();
        _skinDispatches.Clear();
        uint skinnedVertexCursor = 0;
        foreach (Placement placement in placements)
        {
            if (placement.JointMatrices.Length > 0 && placement.Model.IsSkinned)
            {
                foreach (ModelNode node in placement.Model.Nodes)
                {
                    if (node.SkinIndex >= 0)
                    {
                        skinnedVertexCursor += node.VertexCount;
                    }
                }
            }
        }

        GpuBuffer? skinnedBuffer = skinnedVertexCursor > 0 ? SkinnedVertexBuffer(frame, slot, skinnedVertexCursor) : null;
        uint skinnedWriteOffset = 0;

        foreach (Placement placement in placements)
        {
            Double3 fromCamera = placement.Position - camera.Position;
            bool upright = placement.IsUpright;
            Matrix4x4 orientation = default;
            Matrix4x4 normalOrientation = default;
            if (!upright)
            {
                // The model's own matrices come first, then the placement's scale and rotation: x' = x * node * (S * R). Normals take transpose(inverse(S * R)) = S^-1 * R.
                orientation = Matrix4x4.CreateScale(placement.Scale) * Matrix4x4.CreateFromQuaternion(placement.Rotation);
                Vector3 s = placement.Scale;
                normalOrientation = Matrix4x4.CreateScale(new Vector3(SafeInverse(s.X), SafeInverse(s.Y), SafeInverse(s.Z))) * Matrix4x4.CreateFromQuaternion(placement.Rotation);
            }

            ulong jointAddress = 0;
            uint jointCount = 0;
            if (skinnedBuffer is not null && placement.JointMatrices.Length > 0 && placement.Model.IsSkinned)
            {
                ReadOnlySpan<Matrix4x4> joints = placement.JointMatrices.Span;
                jointCount = (uint)joints.Length;
                FrameAllocation jointAlloc = frame.Allocate(joints.Length * sizeof(Matrix4x4), 16);
                joints.CopyTo(new Span<Matrix4x4>(jointAlloc.Memory, joints.Length));
                jointAddress = jointAlloc.Address;
                if (pathTracing)
                {
                    pathHash.Add(MemoryMarshal.AsBytes(joints));
                }
            }

            List<GpuMaterialResource?> slotOverrides = _gather.SlotOverrides;
            int nodeIndex = -1;
            foreach (ModelNode node in placement.Model.Nodes)
            {
                nodeIndex++;
                // A slot's own material wins over the one for every slot, which wins over the model's.
                GpuMaterialResource? materialOverride = placement.MaterialFor(node.Material, slotOverrides);
                int index = all.Count;
                GpuInstance instance = default;
                bool isSkinnedNode = jointAddress != 0 && node.SkinIndex >= 0 && node.VertexCount > 0;
                Vector3 offset = isSkinnedNode ? Vector3.Zero : node.Offset;
                Vector3 boxCenter = node.BoxCenter;
                Vector3 boxExtents = node.BoxExtents;
                if (isSkinnedNode)
                {
                    // Per glTF 2.0 §3.7.3.1, skinned meshes ignore the node's own local transform.
                    instance.World = upright ? Matrix4x4.Identity : orientation;
                    instance.NormalMatrix = upright ? Matrix4x4.Identity : normalOrientation;
                    if (!upright)
                    {
                        boxCenter = Vector3.TransformNormal(boxCenter, orientation);
                        boxExtents = RenderScene.WorldExtents(boxExtents, orientation);
                    }
                }
                else if (upright)
                {
                    instance.World = node.World;
                    instance.NormalMatrix = node.Normal;
                }
                else
                {
                    instance.World = node.World * orientation;
                    instance.NormalMatrix = node.Normal * normalOrientation;
                    offset = Vector3.TransformNormal(offset, orientation);
                    boxCenter = Vector3.TransformNormal(boxCenter, orientation);
                    boxExtents = RenderScene.WorldExtents(boxExtents, orientation);
                }

                instance.World.Translation = (Vector3)(fromCamera + offset);
                ulong verticesAddress;
                if (isSkinnedNode)
                {
                    uint outOffset = skinnedWriteOffset;
                    skinnedWriteOffset += node.VertexCount;
                    instance.VertexOffset = outOffset;
                    verticesAddress = skinnedBuffer!.Address;
                    _skinDispatches.Add(new SkinDispatch(
                        placement.Model.Vertices.Address,
                        placement.Model.SkinVertices!.Address,
                        jointAddress,
                        skinnedBuffer.Address,
                        node.VertexOffset,
                        outOffset,
                        node.VertexCount,
                        jointCount));
                }
                else
                {
                    instance.VertexOffset = node.VertexOffset;
                    verticesAddress = placement.Model.Vertices.Address;
                }

                instance.Material = materialOverride is not null ? 0u : node.Material;
                DrawClass drawClass = materialOverride?.Class ?? node.Class;
                bool doubleSided = materialOverride?.DoubleSided ?? node.DoubleSided;
                CustomPipelines? custom = materialOverride?.Shader?.Current;
                GpuBuffer materialsBuffer = materialOverride?.Buffer ?? placement.Model.Materials;
                Vector3 center = (Vector3)fromCamera + boxCenter;
                instance.BoxCenter = new Vector4(center, 0f);
                instance.BoxExtents = new Vector4(boxExtents, 0f);
                instance.Vertices = verticesAddress;
                instance.Materials = materialsBuffer.Address;
                instance.FirstIndex = node.FirstIndex;
                instance.IndexCount = node.IndexCount;
                instance.Flags = DrawBuckets.FlagsOf(drawClass, doubleSided, isSkinnedNode);
                instance.Bucket = DrawBuckets.BucketOf(drawClass, doubleSided, CustomShaderNumber(custom));

                // The GPU culls and lists the opaque and masked draws that have something to draw: the instance says which range of commands it goes in. Blended ones are sorted, and drawn, by the CPU.
                instance.Range = drawClass == DrawClass.Blend || node.IndexCount == 0 ? GpuInstance.NoRange : _ranges.Add(instance.Bucket, placement.Model.IndexRange.Buffer);

                if (rayTracing)
                {
                    instance.Indices = placement.Model.IndexRange.Buffer.Address;
                    if (!isSkinnedNode)
                    {
                        instance.Blas = _rayTracing!.BlasAddress(placement.Model, nodeIndex);
                    }
                    else if (node.IndexCount > 0)
                    {
                        // A skinned mesh's triangles are this frame's skinned vertices: its structure is built from them after the skinning pass, and refitted every frame (RayTracingScene.SkinnedBlasAddress).
                        var skinnedGeometry = new TriangleGeometry(
                            verticesAddress + ((ulong)instance.VertexOffset * (ulong)sizeof(Vertex)),
                            (uint)sizeof(Vertex),
                            node.VertexCount,
                            placement.Model.IndexRange.Buffer.Address + ((ulong)node.FirstIndex * sizeof(uint)),
                            node.IndexCount,
                            node.Class == DrawClass.Opaque);
                        instance.Blas = _rayTracing!.SkinnedBlasAddress(frame, placement.Key, nodeIndex, placement.Model, skinnedGeometry);
                    }

                    if (instance.Blas != 0)
                    {
                        rayTracingActive++;
                    }
                }

                destination[index] = instance;
                if (pathTracing)
                {
                    pathHash.Add((ulong)(materialOverride?.Id ?? placement.Model.Id));
                    pathHash.Add((ulong)placement.Model.Id);
                    pathHash.Add(in instance);
                }

                var draw = new Draw((uint)index, node.FirstIndex, node.IndexCount, drawClass, doubleSided, center, boxExtents, placement.Model.IndexRange.Buffer, isSkinnedNode, custom);
                all.Add(draw);
                if (drawClass == DrawClass.Blend)
                {
                    _blendDraws.Add(draw);
                }
            }
        }

        _ranges.Layout();
        if (rayTracing)
        {
            _rayTracing!.EndFrame(frame);
        }

        instancesZone.Dispose();

        // Lights: uploaded every frame so they can move.
        int lightCount = Math.Min(_gather.Lights.Count, MaxLights);
        FrameAllocation lightMemory = frame.Allocate(Math.Max(1, lightCount) * sizeof(GpuLight), 16);
        var gpuLights = (GpuLight*)lightMemory.Memory;
        for (int i = 0; i < lightCount; i++)
        {
            gpuLights[i] = _gather.Lights[i];
        }

        // The exposure: the scene's luminance (cd/m2) is multiplied by it in the forward pass. With auto-exposure it is the one the previous frame's histogram led to (so no frame waits for the
        // GPU); the first frame, and the one after a switch from another mode, uses the manual EV100 and then starts the adaptation at the exposure the histogram calls for.
        bool autoExposure = settings.ExposureMode == ExposureMode.Auto;
        bool useAdapted = autoExposure && _exposureValid;
        bool resetAdaptation = autoExposure && !_exposureValid;
        float compensation = MathF.Max(settings.Exposure, 1e-4f) * MathF.Max(settings.DevExposure, 1e-4f);
        float deltaTime = settings.DeltaTime ?? MeasureDeltaTime(autoExposure);
        _exposureValid = autoExposure;

        // The sky: the atmosphere, or an environment map that could be read. It lights the scene from every direction and, for the atmosphere, colours the sun by the air its light came through.
        Vector3 toSun = _gather.SunDirection.LengthSquared() > 1e-12f ? Vector3.Normalize(_gather.SunDirection) : Vector3.UnitY;
        SkyLighting? lighting = null;
        if (_gather.Sky is { } sky && (sky.Source == (byte)SkySource.Atmosphere || (sky.Source == (byte)SkySource.EnvironmentMap && _gather.SkyMap is not null)))
        {
            _sky ??= new SkyRenderer(_device, _shaders);
            lighting = _sky.Prepare(frame, sky, sky.Source == (byte)SkySource.Atmosphere ? null : _gather.SkyMap, toSun, _gather.SunColor, camera.Position.Y);
        }

        Vector3 sunColor = lighting?.SunColor ?? _gather.SunColor;

        // Shadows: 4 stabilized directional cascades for the sun, plus a local shadow atlas for closest shadow-casting spot/point lights.
        int csmSize = Math.Clamp(settings.ShadowMapSize, 128, 8192);
        int localAtlasSize = Math.Clamp(settings.LocalShadowAtlasSize, 128, 8192);
        int localTileSize = Math.Clamp(settings.LocalShadowTileSize, 64, localAtlasSize);
        float shadowDistance = MathF.Max(settings.ShadowDistance, near + 1f);
        bool sunShadowed = settings.Shadows && _gather.SunCastsShadows && sunColor.LengthSquared() > 0f;
        bool hasSunShadows = sunShadowed && !rayShadows && !pathTracing;   // the cascades: rays take their place

        CascadeData[] cascades = [];
        ulong cascadeAddress = 0;
        if (hasSunShadows)
        {
            float sceneMaxLightZ = float.NegativeInfinity;
            for (int i = 0; i < all.Count; i++)
            {
                Draw draw = all[i];
                float extentAlongSun = (MathF.Abs(toSun.X) * draw.Extents.X) + (MathF.Abs(toSun.Y) * draw.Extents.Y) + (MathF.Abs(toSun.Z) * draw.Extents.Z);
                sceneMaxLightZ = MathF.Max(sceneMaxLightZ, Vector3.Dot(draw.Center, toSun) + extentAlongSun);
            }

            if (float.IsNegativeInfinity(sceneMaxLightZ))
            {
                sceneMaxLightZ = 0f;
            }

            Span<float> splits = stackalloc float[ShadowMath.CascadeCount + 1];
            ShadowMath.ComputeSplitDistances(near, shadowDistance, settings.ShadowSplitLambda, splits);
            cascades = new CascadeData[ShadowMath.CascadeCount];
            FrameAllocation cascadeMemory = frame.Allocate(ShadowMath.CascadeCount * sizeof(GpuShadowCascade), 16);
            var gpuCascades = (GpuShadowCascade*)cascadeMemory.Memory;
            float camAspect = width / (float)height;
            for (int c = 0; c < ShadowMath.CascadeCount; c++)
            {
                CascadeData cascade = ShadowMath.ComputeDirectionalCascade(camera, camAspect, toSun, splits[c], splits[c + 1], csmSize, sceneMaxLightZ);
                cascades[c] = cascade;
                gpuCascades[c] = new GpuShadowCascade
                {
                    ViewProj = cascade.ViewProj,
                    Params = new Vector4(cascade.SplitFar, cascade.WorldTexelSize, settings.ShadowNormalBias, settings.ShadowDepthBias),
                };
            }

            cascadeAddress = cascadeMemory.Address;
        }

        List<LocalShadowTile> localTiles = [];
        ulong localShadowAddress = 0;
        bool rayLocalShadows = false;
        if (rayShadows || pathTracing)
        {
            // Every light that casts a shadow is traced: there is no atlas to win a tile of. spot.z is 0 for those and -1 for the others (forward.slang, pathtrace.slang).
            for (int i = 0; i < lightCount; i++)
            {
                bool casts = _gather.LightCastsShadows[i];
                gpuLights[i].Spot.Z = casts ? 0f : -1f;
                rayLocalShadows |= casts;
            }
        }
        else if (settings.Shadows && lightCount > 0)
        {
            Span<int> baseTiles = stackalloc int[lightCount];

            // Every light that has tiles has a view of commands in the cull pass: the frame's instances make the commands of a view many, so the closest lights get theirs and the others no shadow (DrawRanges.MaxCommands).
            int maxShadowLights = _ranges.LocalViewBudget(1 + (hasSunShadows ? ShadowMath.CascadeCount : 0));
            localTiles = ShadowMath.AllocateLocalShadowTiles(_gather.Lights, _gather.LightCastsShadows, lightCount, localAtlasSize, localTileSize, baseTiles, maxShadowLights);
            for (int i = 0; i < lightCount; i++)
            {
                gpuLights[i].Spot.Z = baseTiles[i] >= 0 ? baseTiles[i] : -1f;
            }

            if (localTiles.Count > 0)
            {
                FrameAllocation localMemory = frame.Allocate(localTiles.Count * sizeof(GpuLocalShadow), 16);
                var gpuLocal = (GpuLocalShadow*)localMemory.Memory;
                for (int t = 0; t < localTiles.Count; t++)
                {
                    LocalShadowTile tile = localTiles[t];
                    bool isPoint = gpuLights[tile.LightIndex].ColorType.W <= 0.5f;
                    gpuLocal[t] = new GpuLocalShadow
                    {
                        ViewProj = tile.ViewProj,
                        AtlasRect = tile.AtlasRect,
                        Params = new Vector4(tile.WorldTexelScale, settings.ShadowNormalBias, settings.ShadowDepthBias, isPoint ? 1f : 0f),
                    };
                }

                localShadowAddress = localMemory.Address;
            }
        }

        bool hasLocalShadows = localTiles.Count > 0;

        // The forward pass records the finest level each streamed texture is sampled at, one uint for each stream id of the streamer (none when no texture is watched).
        int feedbackIds = TextureStreaming && !pathTracing && _textures.Value.IdCapacity > 1 ? _textures.Value.IdCapacity : 0;   // the path tracer records none: the demand of the placements is all the streamer has

        FrameAllocation dataMemory = frame.Allocate(sizeof(GpuFrameData), 16);
        *(GpuFrameData*)dataMemory.Memory = new GpuFrameData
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
            Instances = instances.Address,
            Lights = lightMemory.Address,
            ClusterBounds = bounds.Address,
            ClusterLights = lists.Address,
            Exposure = new Vector4(compensation * ExposureMath.Scale(settings.ManualEv100), compensation, useAdapted ? 1f : 0f, 0f),
            ExposureState = _exposureState.Address,
            DfgTexture = _dfg.TextureIndex,
            DfgSampler = _dfg.SamplerIndex,
            Environment = lighting?.Environment ?? default,
            EnvironmentScale = lighting?.Scale ?? default,
            EnvironmentRotation = lighting?.Rotation ?? default,
            Irradiance = lighting?.Irradiance ?? 0,
            ShadowCascades = cascadeAddress,
            LocalShadows = localShadowAddress,
            ShadowMaps = new UInt4(0, 0, 0, hasSunShadows ? (uint)ShadowMath.CascadeCount : 0u),
            ShadowParams = new Vector4(1f / csmSize, shadowDistance * 0.9f, shadowDistance, 1f / localAtlasSize),
            Jitter = new Vector4(jitterNdc.X, jitterNdc.Y, 0f, 0f),
            PostMaps = new UInt4(0, FeedbackPixelMask, 0, 0),
            RayShadows = rayShadows
                ? new Vector4(
                    MathF.Cos(Math.Clamp(float.IsFinite(settings.SunAngularDiameter) ? settings.SunAngularDiameter : 0f, 0f, 20f) * (MathF.PI / 180f) * 0.5f),
                    Math.Clamp(settings.RayTracedShadowSamples, 1, 8),
                    (sunShadowed ? RayShadowFlags.Sun : 0u) | (rayLocalShadows ? RayShadowFlags.Local : 0u),
                    0f)
                : default,
            RayReflections = rayReflections
                ? new Vector4(
                    1f,
                    float.IsFinite(settings.RayTracedReflectionsMaxRoughness) ? Math.Clamp(settings.RayTracedReflectionsMaxRoughness, 0f, 1f) : 0.5f,
                    (sunShadowed ? RayReflectionFlags.Sun : 0u) | (settings.Shadows && lightCount > 0 ? RayReflectionFlags.Local : 0u),
                    0f)
                : default,
            // Never null, whatever the count: llvmpipe loads the first record before it looks at the count, and a null pointer crashes it. Without volumes the frame record itself is something to read (and nothing uses it).
            GiVolumes = giPlan?.RecordsAddress ?? dataMemory.Address,
            GiCount = (uint)(giPlan?.Volumes.Count ?? 0),
            GiFlagBits = GiNoVisibility ? GiFrameFlags.NoVisibility : 0u,
        };
        ulong frameAddress = dataMemory.Address;
        if (giPlan is not null)
        {
            giPlan.FrameAddress = frameAddress;
        }

        // The path tracer's sample of the frame: its sum starts again when anything that makes the picture is different from the last frame's.
        (GpuBuffer? Buffer, uint SampleIndex, bool Add) pathSample = default;
        if (pathTracing)
        {
            pathHash.Add(width);
            pathHash.Add(height);
            pathHash.Add(view);
            pathHash.Add(unjitteredProjection);
            pathHash.Add(camera.Position.X);
            pathHash.Add(camera.Position.Y);
            pathHash.Add(camera.Position.Z);
            pathHash.Add(Math.Clamp(settings.PathTracerMaxBounces, 0, 64));
            pathHash.Add(float.IsFinite(settings.SunAngularDiameter) ? settings.SunAngularDiameter : 0f);
            pathHash.Add(float.IsFinite(settings.PathTracerClamp) ? settings.PathTracerClamp : 0f);
            pathHash.Add(settings.PathTracerBsdfOnly);
            pathHash.Add(instanceCount);
            pathHash.Add(MemoryMarshal.AsBytes(new ReadOnlySpan<GpuLight>(gpuLights, lightCount)));
            pathHash.Add(toSun);
            pathHash.Add(sunColor);
            pathHash.Add(_gather.SunCastsShadows);
            pathHash.Add(_gather.AmbientSky);
            pathHash.Add(_gather.AmbientGround);
            if (lighting is { } skyLighting)
            {
                pathHash.Add(skyLighting.Environment.X);
                pathHash.Add(skyLighting.Environment.Z);
                pathHash.Add(skyLighting.Scale);
                pathHash.Add(skyLighting.Rotation);
            }

            pathSample = PlanPathTracerSample(frame, width, height, pathHash.Value, settings.PathTracerSamples);
        }

        PathTracedLastFrame = pathTracing;

        // The camera's basis is in the rows of its view matrix; the boxes are camera-relative already, so the frustum needs no offset. The cull pass and the blended draws' CPU culling test the same planes.
        var basisRight = new Vector3(view.M11, view.M21, view.M31);
        var basisUp = new Vector3(view.M12, view.M22, view.M32);
        var basisForward = new Vector3(-view.M13, -view.M23, -view.M33);
        Frustum frustum = Frustum.FromCamera(basisRight, basisUp, basisForward, MathF.Tan(camera.VerticalFov * 0.5f), width / (float)height, near);

        // The opaque and masked draws are culled and listed by the GPU (the cull pass below). The blended ones are drawn far to near, which needs them on the CPU: culled here, with SIMD, then sorted.
        List<Draw> blend = _blendDraws;
        int blendCulled = 0;
        if (settings.CullDraws && blend.Count > 0)
        {
            if (_boxes.Count < blend.Count)
            {
                _boxes = new BoxSet((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(blend.Count, 64)));
                _visible = new byte[_boxes.ResultLength];
            }

            for (int i = 0; i < blend.Count; i++)
            {
                _boxes.Set(i, blend[i].Center, blend[i].Extents);
            }

            using (Profiler.Zone(s_cullZone))
            {
                FrustumCulling.Cull(frustum, _boxes, _visible);
            }

            int kept = 0;
            for (int i = 0; i < blend.Count; i++)
            {
                if (!blend[i].IsSkinned && !FrustumCulling.IsVisible(_visible, i))
                {
                    blendCulled++;
                    continue;
                }

                blend[kept++] = blend[i];
            }

            blend.RemoveRange(kept, blend.Count - kept);
        }

        // Blended surfaces are drawn far to near; the centers are offsets from the camera.
        blend.Sort((a, b) => b.Center.LengthSquared().CompareTo(a.Center.LengthSquared()));

        var graph = new RenderGraph(_device, _pool);
        ImageHandle output = target.Backbuffer is { } back
            ? graph.ImportBackbuffer(back)
            : graph.ImportImage("Output", target.Image!, ImageState.Undefined, target.Sampled ? ImageState.ShaderRead : ImageState.TransferSource, output: true, sampledIndex: target.SampledIndex);
        ImageHandle depth = graph.CreateImage("Depth", new ImageDescription(PixelFormat.D32Sfloat, width, height, ImageUsage.DepthStencilAttachment | ImageUsage.Sampled));
        ImageHandle hdr = graph.CreateImage("HDR color", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, width, height, ImageUsage.ColorAttachment | ImageUsage.Sampled | (pathTracing ? ImageUsage.Storage : 0)));
        BufferHandle clusterBounds = graph.ImportBuffer("Cluster bounds", bounds, BufferState.ShaderRead, BufferState.ShaderRead);
        BufferHandle clusterLists = graph.ImportBuffer("Cluster lights", lists, BufferState.ShaderRead, BufferState.ShaderRead);
        BufferHandle skinnedVertices = default;
        if (_skinDispatches.Count > 0 && skinnedBuffer is not null)
        {
            skinnedVertices = graph.ImportBuffer("Skinned vertices", skinnedBuffer, BufferState.ShaderRead, BufferState.ShaderRead);
            graph.AddPass("Skinning", PassType.Compute, pass =>
            {
                pass.Write(skinnedVertices);
                pass.Execute(context =>
                {
                    CommandRecorder recorder = context.Recorder;
                    recorder.BindPipeline(_skinning.Current.SkinVertices);
                    for (int i = 0; i < _skinDispatches.Count; i++)
                    {
                        SkinDispatch d = _skinDispatches[i];
                        recorder.PushConstants(new GpuSkinningPush
                        {
                            SourceVertices = d.SourceVertices,
                            SkinVertices = d.SkinVertices,
                            JointMatrices = d.JointMatrices,
                            OutputVertices = d.OutputVertices,
                            SourceOffset = d.SourceOffset,
                            OutputOffset = d.OutputOffset,
                            VertexCount = d.VertexCount,
                            JointCount = d.JointCount,
                        });
                        recorder.Dispatch((d.VertexCount + 63) / 64);
                    }
                });
            });
        }

        BufferHandle tlasStructure = default;
        if (rayTracing && instanceCount > 0)
        {
            tlasStructure = AddRayTracingPasses(graph, frame, slot, instances, instanceCount, rayTracingActive, skinnedVertices);
        }
        else
        {
            _rayTracingStats = default;
        }

        // The auto-exposure's buffers are outputs, so the passes that write them are not culled; they stay readable between frames.
        BufferHandle exposureState = default;
        BufferHandle histogram = default;
        if (autoExposure)
        {
            exposureState = graph.ImportBuffer("Exposure state", _exposureState, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
            histogram = graph.ImportBuffer("Luminance histogram", _histogram, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        }

        int draws = 0;

        // The cull pass: one thread per instance and view tests the instance's box against the view and appends the draw of a survivor to its range of commands in that view's copy of them (cull.slang). The views are
        // the main camera's frustum, each cascade's box and each shadow-casting light's sphere (the six tiles of a point light draw what one sphere lists). The counters are zeroed first (and, without draws that take
        // their count from the GPU, the commands: an unused one has an instance count of 0); a copy of them goes to this slot's readback buffer for the statistics. It comes before every pass that draws.
        BufferHandle drawCommands = default;
        BufferHandle drawCounts = default;
        int cascadeFirstView = 1;
        int[] viewWeights = [];

        // Occlusion culling: the camera's view is also tested against the pyramid of the frame before when there is one (it was made at this size, and by the frame right before), and what it hides is tested again
        // after the depth prepass. The pyramid is made from every frame's final depth, whatever the first phase did.
        DepthPyramid? pyramid = null;
        bool twoPhases = false;
        if (settings.OcclusionCulling && settings.CullDraws && !pathTracing && _ranges.Count > 0 && width >= 1 && height >= 1)
        {
            if (_pyramid is null || _pyramid.DepthWidth != width || _pyramid.DepthHeight != height)
            {
                if (_pyramid is not null)
                {
                    frame.Defer(_pyramid);
                }

                _pyramid = new DepthPyramid(_device, width, height);
                _pyramidValid = false;
            }

            pyramid = _pyramid;
            twoPhases = _pyramidValid;
        }
        else
        {
            _pyramidValid = false;
        }

        Matrix4x4 viewProjUnjittered = view * unjitteredProjection;
        var occlusion = new OcclusionPlan(pyramid, twoPhases, _pyramidViewProj, twoPhases ? (Vector3)(camera.Position - _pyramidCameraPosition) : Vector3.Zero, viewProjUnjittered, near);
        ImageHandle pyramidHandle = pyramid is null
            ? default
            : graph.ImportImage("Depth pyramid", pyramid.Image, pyramid.State, ImageState.ShaderRead, output: true, sampledIndex: pyramid.SampledIndex, storageIndex: pyramid.StorageIndex);
        CullHandles cull = default;
        if (_ranges.Count > 0 && !pathTracing)
        {
            List<GpuCullView> views = _cullViews;
            views.Clear();
            _viewOfTile.Clear();
            views.Add(new GpuCullView { Kind = CullViewKind.Frustum, Data0 = frustum.Left, Data1 = frustum.Right, Data2 = frustum.Bottom, Data3 = frustum.Top, Data4 = frustum.Near });
            if (hasSunShadows)
            {
                foreach (CascadeData cascade in cascades)
                {
                    Matrix4x4 toLight = cascade.LightView;
                    views.Add(new GpuCullView
                    {
                        Kind = CullViewKind.Ortho,
                        Data0 = new Vector4(toLight.M11, toLight.M21, toLight.M31, 0f),
                        Data1 = new Vector4(toLight.M12, toLight.M22, toLight.M32, 0f),
                        Data2 = new Vector4(toLight.M13, toLight.M23, toLight.M33, 0f),
                        Data3 = new Vector4(cascade.Left, cascade.Right, cascade.Bottom, cascade.Top),
                        Data4 = new Vector4(cascade.ZMin, cascade.ZMax, 0f, 0f),
                    });
                }
            }

            // The tiles of one light follow each other and share its sphere.
            for (int t = 0; t < localTiles.Count; t++)
            {
                if (t == 0 || localTiles[t].LightIndex != localTiles[t - 1].LightIndex)
                {
                    views.Add(new GpuCullView { Kind = CullViewKind.Sphere, Data0 = new Vector4(localTiles[t].Position, localTiles[t].Radius) });
                }

                _viewOfTile.Add(views.Count - 1);
            }

            viewWeights = _viewWeights[slot] is { } kept && kept.Length >= views.Count ? kept : (_viewWeights[slot] = new int[Math.Max(views.Count, 8)]);
            Array.Clear(viewWeights);
            for (int c = 0; hasSunShadows && c < ShadowMath.CascadeCount; c++)
            {
                viewWeights[cascadeFirstView + c] = 1;
            }

            foreach (int tileView in _viewOfTile)
            {
                viewWeights[tileView]++;
            }

            cull = AddCullPasses(graph, frame, slot, frameAddress, CollectionsMarshal.AsSpan(views), settings.CullDraws, all.Count, occlusion, pyramidHandle);
            (drawCommands, drawCounts) = (cull.Commands, cull.Counts);
            if (!twoPhases)
            {
                AddReadCounts(graph, cull);
            }
        }

        int occludedView = _cullViews.Count;

        bool shadowsDrawn = _ranges.Count > 0;

        ImageHandle sunShadowMap = default;
        if (hasSunShadows)
        {
            sunShadowMap = graph.CreateImage(
                "Sun shadow map",
                new ImageDescription(PixelFormat.D32Sfloat, (uint)csmSize, (uint)csmSize, ImageUsage.DepthStencilAttachment | ImageUsage.Sampled, ArrayLayers: ShadowMath.CascadeCount));
            for (int c = 0; c < ShadowMath.CascadeCount; c++)
            {
                int cascadeIndex = c;
                ulong vpAddress = cascadeAddress + (ulong)(cascadeIndex * sizeof(GpuShadowCascade));
                graph.AddPass($"Shadow cascade {cascadeIndex}", PassType.Graphics, pass =>
                {
                    pass.WriteDepth(sunShadowMap, clear: 0f, range: SubresourceRange.Layer((uint)cascadeIndex));
                    if (_skinDispatches.Count > 0)
                    {
                        pass.Read(skinnedVertices);
                    }

                    if (shadowsDrawn)
                    {
                        pass.ReadIndirect(drawCommands);
                        pass.ReadIndirect(drawCounts);
                    }

                    pass.Execute(context =>
                    {
                        if (shadowsDrawn)
                        {
                            DrawIndirect(context.Recorder, frameAddress, context.Buffer(drawCommands), context.Buffer(drawCounts), cascadeFirstView + cascadeIndex, vpAddress, _shadow.Current.Opaque, _shadow.Current.Mask, null, static custom => custom.Shadow?.Mask);
                        }
                    });
                });
            }
        }

        ImageHandle localShadowAtlas = default;
        if (hasLocalShadows)
        {
            localShadowAtlas = graph.CreateImage(
                "Local shadow atlas",
                new ImageDescription(PixelFormat.D32Sfloat, (uint)localAtlasSize, (uint)localAtlasSize, ImageUsage.DepthStencilAttachment | ImageUsage.Sampled));
            graph.AddPass("Local shadows", PassType.Graphics, pass =>
            {
                pass.WriteDepth(localShadowAtlas, clear: 0f);
                if (_skinDispatches.Count > 0)
                {
                    pass.Read(skinnedVertices);
                }

                if (shadowsDrawn)
                {
                    pass.ReadIndirect(drawCommands);
                    pass.ReadIndirect(drawCounts);
                }

                pass.Execute(context =>
                {
                    if (!shadowsDrawn)
                    {
                        return;
                    }

                    CommandRecorder recorder = context.Recorder;
                    GpuBuffer commands = context.Buffer(drawCommands);
                    GpuBuffer counts = context.Buffer(drawCounts);
                    for (int t = 0; t < localTiles.Count; t++)
                    {
                        LocalShadowTile tile = localTiles[t];
                        ulong vpAddress = localShadowAddress + (ulong)(t * sizeof(GpuLocalShadow));
                        recorder.SetViewport(tile.TileX, tile.TileY, (uint)localTileSize, (uint)localTileSize);
                        DrawIndirect(recorder, frameAddress, commands, counts, _viewOfTile[t], vpAddress, _shadow.Current.Opaque, _shadow.Current.Mask, null, static custom => custom.Shadow?.Mask);
                    }
                });
            });
        }

        if (pathTracing)
        {
            // Nothing is drawn into depth, but the debug draw tests against an image: a cleared one (far everywhere) lets its lines show over the picture.
            if (settings.DebugDraw is { IsEmpty: false })
            {
                graph.AddPass("Depth prepass", PassType.Graphics, pass => pass.WriteDepth(depth));
            }
        }
        else
        {
            graph.AddPass("Depth prepass", PassType.Graphics, pass =>
            {
                pass.WriteDepth(depth);
                if (_skinDispatches.Count > 0)
                {
                    pass.Read(skinnedVertices);
                }

                if (_ranges.Count > 0)
                {
                    pass.ReadIndirect(drawCommands);
                    pass.ReadIndirect(drawCounts);
                }

                pass.Execute(context =>
                {
                    if (_ranges.Count > 0)
                    {
                        DrawIndirect(context.Recorder, frameAddress, context.Buffer(drawCommands), context.Buffer(drawCounts), 0, 0, _depth.Current.Opaque, _depth.Current.Mask, null, static custom => custom.Depth?.Mask);
                    }
                });
            });
        }

        // The second phase: the pyramid of the depth the first phase drew, the instances it marked tested against it, and a second depth prepass that adds what they leave to the same depth.
        if (twoPhases)
        {
            AddPyramidPasses(graph, depth, pyramidHandle, pyramid!, "Depth pyramid");
            AddCullOccluded(graph, frame, frameAddress, cull, occlusion, pyramidHandle, occludedView);
            AddReadCounts(graph, cull);
            graph.AddPass("Depth prepass 2", PassType.Graphics, pass =>
            {
                pass.WriteDepth(depth, clear: null);
                if (_skinDispatches.Count > 0)
                {
                    pass.Read(skinnedVertices);
                }

                pass.ReadIndirect(drawCommands);
                pass.ReadIndirect(drawCounts);
                pass.Execute(context => DrawIndirect(context.Recorder, frameAddress, context.Buffer(drawCommands), context.Buffer(drawCounts), occludedView, 0, _depth.Current.Opaque, _depth.Current.Mask, null, static custom => custom.Depth?.Mask));
            });
        }

        // The pyramid of the final depth is the next frame's.
        if (pyramid is not null)
        {
            AddPyramidPasses(graph, depth, pyramidHandle, pyramid, "Final depth pyramid");
        }

        if (rebuild)
        {
            graph.AddPass("Build clusters", PassType.Compute, pass =>
            {
                pass.Write(clusterBounds);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_clusters.Current.Build);
                    context.Recorder.PushConstants(new GpuFramePush { Frame = frameAddress });
                    context.Recorder.Dispatch((ClusterGrid.Total + 63) / 64);
                });
            });
        }

        if (lighting is not null)
        {
            _sky!.AddPasses(graph);
        }

        if (giPlan is not null)
        {
            // After "Build TLAS" and the sky's passes (the probes' rays read both), before the forward pass that reads the atlases.
            uint giTraceFlags = (sunShadowed ? GiTraceFlags.SunShadow : 0u) | (settings.Shadows && lightCount > 0 ? GiTraceFlags.LocalShadow : 0u);
            AddGiPasses(graph, giPlan, tlasStructure, slot, (GpuFrameData*)dataMemory.Memory, giTraceFlags, skinnedVertices, lighting is not null ? _sky : null);
        }

        if (!pathTracing)
        {
            graph.AddPass("Cull lights", PassType.Compute, pass =>
            {
                pass.Read(clusterBounds);
                pass.Write(clusterLists);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_clusters.Current.Cull);
                    context.Recorder.PushConstants(new GpuFramePush { Frame = frameAddress });
                    context.Recorder.Dispatch((ClusterGrid.Total + 63) / 64);
                });
            });
        }

        // The ambient occlusion: traced with rays when the frame has the structures (it replaces GTAO's horizon pass, whether GTAO is on or not), else GTAO's when that is on.
        bool rtAo = rayTracing && !pathTracing && settings.RayTracedAo && tlasStructure.IsValid && EnsureRtAoPipelines();
        bool enableGtao = (settings.Gtao || rtAo) && !pathTracing;
        ImageHandle gtao = default;
        if (enableGtao)
        {
            ImageHandle gtaoRaw = graph.CreateImage("GTAO", new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.Storage | ImageUsage.Sampled));
            gtao = graph.CreateImage("GTAO denoise", new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.Storage | ImageUsage.Sampled));
            uint gtaoFrame = enableTaa ? (uint)_taaFrameIndex : 0u;
            float gtaoRadius = float.IsFinite(settings.GtaoRadius) ? MathF.Max(settings.GtaoRadius, 0.05f) : 0.75f;
            float gtaoStrength = float.IsFinite(settings.GtaoStrength) ? MathF.Max(settings.GtaoStrength, 0f) : 1f;

            if (rtAo)
            {
                // After "Build TLAS" (it reads the structure) and the depth prepass (it reads the depth).
                int aoRays = Math.Clamp(settings.RayTracedAoRays, 1, 8);
                graph.AddPass("RT AO", PassType.Compute, pass =>
                {
                    pass.ReadSampled(depth);
                    pass.ReadAccelerationStructure(tlasStructure);
                    pass.WriteStorage(gtaoRaw);
                    pass.Execute(context =>
                    {
                        context.Recorder.BindPipeline(_rtAo!.Current.Compute);
                        context.Recorder.PushConstants(new GpuRtAoPush
                        {
                            Frame = frameAddress,
                            Tlas = _rayTracing!.Tlas(slot)!.Address,
                            Depth = context.Image(depth).SampledIndex,
                            Output = context.Image(gtaoRaw).StorageIndex,
                            Width = width,
                            Height = height,
                            FrameIndex = gtaoFrame,
                            Rays = (uint)aoRays,
                            Radius = gtaoRadius,
                            Strength = gtaoStrength,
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
                    pass.WriteStorage(gtaoRaw);
                    pass.Execute(context =>
                    {
                        context.Recorder.BindPipeline(_gtao.Current.Compute);
                        context.Recorder.PushConstants(new GpuGtaoPush
                        {
                            Frame = frameAddress,
                            Depth = context.Image(depth).SampledIndex,
                            Input = 0,
                            Output = context.Image(gtaoRaw).StorageIndex,
                            Width = width,
                            Height = height,
                            FrameIndex = gtaoFrame,
                            Radius = gtaoRadius,
                            Strength = gtaoStrength,
                        });
                        context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
                    });
                });
            }

            graph.AddPass("GTAO denoise", PassType.Compute, pass =>
            {
                pass.ReadSampled(depth);
                pass.ReadSampled(gtaoRaw);
                pass.WriteStorage(gtao);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_gtao.Current.Denoise);
                    context.Recorder.PushConstants(new GpuGtaoPush
                    {
                        Frame = frameAddress,
                        Depth = context.Image(depth).SampledIndex,
                        Input = context.Image(gtaoRaw).SampledIndex,
                        Output = context.Image(gtao).StorageIndex,
                        Width = width,
                        Height = height,
                        FrameIndex = gtaoFrame,
                        Radius = gtaoRadius,
                        Strength = gtaoStrength,
                    });
                    context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
                });
            });
        }

        BufferHandle feedback = default;
        if (feedbackIds > 0)
        {
            feedback = graph.CreateBuffer("Texture feedback", (ulong)feedbackIds * sizeof(uint), BufferUsage.Storage);
            graph.AddPass("Clear texture feedback", PassType.Transfer, pass =>
            {
                pass.CopyTo(feedback);
                pass.Execute(context => context.Recorder.FillBuffer(context.Buffer(feedback), TextureStreamPolicy.NoFeedback));
            });
        }

        if (pathTracing)
        {
            // One sample per pixel of the sum, traced from the pixels' cameras into the HDR image (the average of what the sum holds, exposed like the forward pass's).
            float sunRadius = MathF.PI / 180f * 0.5f * Math.Clamp(float.IsFinite(settings.SunAngularDiameter) ? settings.SunAngularDiameter : 0f, 0f, 20f);
            GpuBuffer sum = pathSample.Buffer!;
            BufferHandle sumHandle = graph.ImportBuffer("Path tracer sum", sum, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
            GpuPathTracePush pushTemplate = PathTracePush(width, height, pathSample.SampleIndex, pathSample.Add, sum.Address, frameAddress, settings, sunRadius, _gather.SunCastsShadows, tlasStructure.IsValid, lighting is not null ? _sky!.DrawPush(frameAddress) : null);
            graph.AddPass("Path tracer", PassType.Compute, pass =>
            {
                pass.ReadWrite(sumHandle);
                pass.WriteStorage(hdr);
                if (tlasStructure.IsValid)
                {
                    pass.ReadAccelerationStructure(tlasStructure);   // ordered after "Build TLAS", which wrote it
                }

                if (_skinDispatches.Count > 0)
                {
                    pass.Read(skinnedVertices);
                }

                if (useAdapted)
                {
                    pass.Read(exposureState);
                }

                if (lighting is not null)
                {
                    _sky!.DeclareReads(pass);
                }

                pass.Execute(context =>
                {
                    var frameData = (GpuFrameData*)dataMemory.Memory;
                    if (tlasStructure.IsValid)
                    {
                        frameData->Tlas = _rayTracing!.Tlas(slot)!.Address;
                    }

                    GpuPathTracePush push = pushTemplate;
                    push.Output = context.Image(hdr).StorageIndex;
                    context.Recorder.BindPipeline(_pathTracer!.Current.Trace);
                    context.Recorder.PushConstants(push);
                    context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
                });
            });
        }
        else
        {
            graph.AddPass("Forward", PassType.Graphics, pass =>
            {
                pass.ReadDepth(depth);
                pass.WriteColor(hdr, new Vector4(settings.SkyColor, 1f));
                pass.Read(clusterLists);
                if (feedbackIds > 0)
                {
                    pass.ReadWrite(feedback);
                }

                if (_skinDispatches.Count > 0)
                {
                    pass.Read(skinnedVertices);
                }
                if (useAdapted)
                {
                    pass.Read(exposureState);
                }

                if (_ranges.Count > 0)
                {
                    pass.ReadIndirect(drawCommands);
                    pass.ReadIndirect(drawCounts);
                }

                if (lighting is not null)
                {
                    _sky!.DeclareReads(pass);
                }

                if (hasSunShadows)
                {
                    pass.ReadSampled(sunShadowMap);
                }

                if (hasLocalShadows)
                {
                    pass.ReadSampled(localShadowAtlas);
                }

                if (rayForward)
                {
                    pass.ReadAccelerationStructure(tlasStructure);   // ordered after "Build TLAS", which wrote it
                }

                if (giPlan is not null)
                {
                    foreach (GiActive volume in giPlan.Volumes)
                    {
                        pass.ReadSampled(volume.IrradianceHandle);   // the diffuse ambient light of the surfaces inside the volume
                        pass.ReadSampled(volume.DistanceHandle);
                    }
                }

                if (enableGtao)
                {
                    pass.ReadSampled(gtao);
                }

                pass.Execute(context =>
                {
                    var frameData = (GpuFrameData*)dataMemory.Memory;
                    if (rayForward)
                    {
                        frameData->Tlas = _rayTracing!.Tlas(slot)!.Address;
                    }

                    if (hasSunShadows)
                    {
                        frameData->ShadowMaps.X = context.Image(sunShadowMap).SampledIndex;
                    }

                    if (hasLocalShadows)
                    {
                        frameData->ShadowMaps.Y = context.Image(localShadowAtlas).SampledIndex;
                    }

                    if (enableGtao)
                    {
                        frameData->PostMaps.X = context.Image(gtao).SampledIndex;
                    }

                    if (feedbackIds > 0)
                    {
                        frameData->Feedback = context.Buffer(feedback).Address;
                    }

                    CommandRecorder recorder = context.Recorder;
                    if (_ranges.Count > 0)
                    {
                        Pipeline[] forwardOpaque = rayForward ? _forwardRt!.Current.Opaque : _forward.Current.Opaque;
                        Func<CustomPipelines, Pipeline[]?> customOpaque = rayForward ? static custom => (custom.ForwardRt ?? custom.Forward).Opaque : static custom => custom.Forward.Opaque;
                        DrawIndirect(recorder, frameAddress, context.Buffer(drawCommands), context.Buffer(drawCounts), 0, 0, forwardOpaque, forwardOpaque, customOpaque, customOpaque);
                        if (twoPhases)
                        {
                            DrawIndirect(recorder, frameAddress, context.Buffer(drawCommands), context.Buffer(drawCounts), occludedView, 0, forwardOpaque, forwardOpaque, customOpaque, customOpaque);
                        }
                    }

                    if (lighting is not null)
                    {
                        _sky!.Draw(recorder, frameAddress);
                    }

                    draws += rayForward
                        ? DrawAll(recorder, _forwardRt!.Current.Blend, blend, frameAddress, static custom => (custom.ForwardRt ?? custom.Forward).Blend)
                        : DrawAll(recorder, _forward.Current.Blend, blend, frameAddress, static custom => custom.Forward.Blend);
                });
            });
        }

        if (feedbackIds > 0)
        {
            GpuBuffer feedbackReadback = FeedbackReadback(frame, slot, feedbackIds);
            BufferHandle feedbackCopy = graph.ImportBuffer("Texture feedback readback", feedbackReadback, BufferState.TransferDestination, BufferState.TransferDestination, output: true);
            graph.AddPass("Read texture feedback", PassType.Transfer, pass =>
            {
                pass.CopyFrom(feedback);
                pass.CopyTo(feedbackCopy);
                pass.Execute(context => context.Recorder.CopyBuffer(context.Buffer(feedback), feedbackReadback, (ulong)feedbackIds * sizeof(uint)));
            });

            _feedbackPending[slot] = feedbackIds;
            _lastFeedbackSlot = slot;
            _lastFeedbackCount = feedbackIds;
        }

        bool hasDebugDraw = settings.DebugDraw is { IsEmpty: false };
        ImageHandle hdrForPost = hdr;
        ImageHandle hdrForTonemap = hdr;
        TaaHistoryBuffer? historyWriteBuffer = null;

        if (enableTaa)
        {
            int writeSlot = _taaWriteIndex;
            int readSlot = 1 - writeSlot;
            historyWriteBuffer = _taaHistory[writeSlot] ??= new TaaHistoryBuffer(_device, width, height, $"TAA history {writeSlot}");
            TaaHistoryBuffer? historyReadBuffer = _taaHistoryValid ? _taaHistory[readSlot] : null;
            bool historyValid = historyReadBuffer is not null;
            ImageHandle historyWrite = graph.ImportImage($"TAA history write {writeSlot}", historyWriteBuffer.Image, historyWriteBuffer.State, ImageState.ShaderRead, output: true, sampledIndex: historyWriteBuffer.SampledIndex, storageIndex: historyWriteBuffer.StorageIndex);
            ImageHandle historyRead = historyValid
                ? graph.ImportImage($"TAA history read {readSlot}", historyReadBuffer!.Image, historyReadBuffer.State, ImageState.ShaderRead, sampledIndex: historyReadBuffer.SampledIndex, storageIndex: historyReadBuffer.StorageIndex)
                : default;
            ImageHandle hdrDebugCopy = hasDebugDraw
                ? graph.CreateImage("HDR TAA debug copy", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, width, height, ImageUsage.ColorAttachment | ImageUsage.Storage | ImageUsage.Sampled))
                : default;

            Vector3 cameraDelta = historyValid ? (Vector3)(camera.Position - _prevCameraPosition) : Vector3.Zero;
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
                if (hasDebugDraw)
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
                        DebugCopyStorage = hasDebugDraw ? context.Image(hdrDebugCopy).StorageIndex : 0u,
                        LinearSampler = _linearClampSamplerIndex,
                        Width = width,
                        Height = height,
                        HistoryValid = historyValid ? 1u : 0u,
                    });
                    context.Recorder.Dispatch((width + 7) / 8, (height + 7) / 8);
                });
            });

            hdrForPost = historyWrite;
            hdrForTonemap = hasDebugDraw ? hdrDebugCopy : historyWrite;
        }

        if (autoExposure)
        {
            // Measured before the debug lines are drawn: they are display-referred colors, not light.
            var push = new GpuExposurePush
            {
                Frame = frameAddress,
                Histogram = _histogram.Address,
                Width = width,
                Height = height,
                Reset = resetAdaptation ? 1u : 0u,
                MinLog2Luminance = ExposureMath.DefaultMinLog2Luminance,
                Log2Range = ExposureMath.DefaultMaxLog2Luminance - ExposureMath.DefaultMinLog2Luminance,
                LowPercentile = Math.Clamp(settings.AutoLowPercentile, 0f, 1f),
                HighPercentile = Math.Clamp(settings.AutoHighPercentile, 0f, 1f),
                MinEv100 = settings.MinEv100,
                MaxEv100 = MathF.Max(settings.MaxEv100, settings.MinEv100),
                SpeedBright = settings.AdaptationSpeedBright,
                SpeedDark = settings.AdaptationSpeedDark,
                DeltaTime = deltaTime,
                MeterSky = lighting is null && !pathTracing ? 0u : 1u,   // the sky, and the path tracer, which has no depth, are measured too
                DarkSceneBias = settings.AutoDarkSceneBias,
            };

            graph.AddPass("Luminance histogram", PassType.Compute, pass =>
            {
                pass.ReadSampled(hdrForPost);
                if (!pathTracing)
                {
                    pass.ReadSampled(depth);
                }

                pass.ReadWrite(histogram);
                if (useAdapted)
                {
                    pass.Read(exposureState);
                }

                pass.Execute(context =>
                {
                    GpuExposurePush constants = push;
                    constants.Texture = context.Image(hdrForPost).SampledIndex;
                    constants.Depth = pathTracing ? 0u : context.Image(depth).SampledIndex;
                    context.Recorder.BindPipeline(_exposure.Current.Histogram);
                    context.Recorder.PushConstants(constants);
                    context.Recorder.Dispatch((width + 15) / 16, (height + 15) / 16);
                });
            });

            graph.AddPass("Resolve exposure", PassType.Compute, pass =>
            {
                pass.ReadWrite(histogram);
                pass.ReadWrite(exposureState);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_exposure.Current.Resolve);
                    context.Recorder.PushConstants(push);
                    context.Recorder.Dispatch(1);
                });
            });
        }

        float bloomIntensity = float.IsFinite(settings.BloomIntensity) ? MathF.Max(settings.BloomIntensity, 0f) : 0f;
        int bloomMips = settings.Bloom && bloomIntensity > 0f ? PostProcessMath.BloomMipCount(width, height) : 0;
        ImageHandle bloomResult = default;
        if (bloomMips > 0)
        {
            uint bloomWidth = Math.Max(1u, width / 2);
            uint bloomHeight = Math.Max(1u, height / 2);
            float bloomThreshold = float.IsFinite(settings.BloomThreshold) ? MathF.Max(settings.BloomThreshold, 0f) : 1f;
            float bloomSoftKnee = float.IsFinite(settings.BloomSoftKnee) ? Math.Clamp(settings.BloomSoftKnee, 0f, 1f) : 0.5f;
            ImageHandle bloomDown = graph.CreateImage("Bloom downsample", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, bloomWidth, bloomHeight, ImageUsage.Storage | ImageUsage.Sampled, MipLevels: (uint)bloomMips));

            for (uint mip = 0; mip < (uint)bloomMips; mip++)
            {
                uint level = mip;
                bool isFirst = level == 0;
                graph.AddPass($"Bloom downsample {level}", PassType.Compute, pass =>
                {
                    if (isFirst)
                    {
                        pass.ReadSampled(hdrForPost);
                    }
                    else
                    {
                        pass.ReadSampled(bloomDown, SubresourceRange.Mip(level - 1));
                    }

                    pass.WriteStorage(bloomDown, SubresourceRange.Mip(level));
                    pass.Execute(context =>
                    {
                        ResolvedImage src = isFirst ? context.Image(hdrForPost) : context.Image(bloomDown, SubresourceRange.Mip(level - 1));
                        ResolvedImage dst = context.Image(bloomDown, SubresourceRange.Mip(level));
                        context.Recorder.BindPipeline(_bloom.Current.Downsample);
                        context.Recorder.PushConstants(new GpuBloomPush
                        {
                            SourceTexture = src.SampledIndex,
                            AdditiveTexture = 0,
                            OutputStorage = dst.StorageIndex,
                            Sampler = _linearClampSamplerIndex,
                            Width = dst.Width,
                            Height = dst.Height,
                            IsFirstPass = isFirst ? 1u : 0u,
                            Threshold = bloomThreshold,
                            SoftKnee = bloomSoftKnee,
                            FilterRadius = 1f,
                            SourceWidth = src.Width,
                            SourceHeight = src.Height,
                        });
                        context.Recorder.Dispatch((dst.Width + 7) / 8, (dst.Height + 7) / 8);
                    });
                });
            }

            if (bloomMips == 1)
            {
                bloomResult = bloomDown;
            }
            else
            {
                ImageHandle bloomUp = graph.CreateImage("Bloom upsample", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, bloomWidth, bloomHeight, ImageUsage.Storage | ImageUsage.Sampled, MipLevels: (uint)(bloomMips - 1)));
                for (int mip = bloomMips - 2; mip >= 0; mip--)
                {
                    uint level = (uint)mip;
                    bool fromDown = mip == bloomMips - 2;
                    graph.AddPass($"Bloom upsample {level}", PassType.Compute, pass =>
                    {
                        if (fromDown)
                        {
                            pass.ReadSampled(bloomDown, SubresourceRange.Mip(level + 1));
                        }
                        else
                        {
                            pass.ReadSampled(bloomUp, SubresourceRange.Mip(level + 1));
                        }

                        pass.ReadSampled(bloomDown, SubresourceRange.Mip(level));
                        pass.WriteStorage(bloomUp, SubresourceRange.Mip(level));
                        pass.Execute(context =>
                        {
                            ResolvedImage src = fromDown
                                ? context.Image(bloomDown, SubresourceRange.Mip(level + 1))
                                : context.Image(bloomUp, SubresourceRange.Mip(level + 1));
                            ResolvedImage add = context.Image(bloomDown, SubresourceRange.Mip(level));
                            ResolvedImage dst = context.Image(bloomUp, SubresourceRange.Mip(level));
                            context.Recorder.BindPipeline(_bloom.Current.Upsample);
                            context.Recorder.PushConstants(new GpuBloomPush
                            {
                                SourceTexture = src.SampledIndex,
                                AdditiveTexture = add.SampledIndex,
                                OutputStorage = dst.StorageIndex,
                                Sampler = _linearClampSamplerIndex,
                                Width = dst.Width,
                                Height = dst.Height,
                                IsFirstPass = 0u,
                                Threshold = 0f,
                                SoftKnee = 0f,
                                FilterRadius = 1f,
                                SourceWidth = src.Width,
                                SourceHeight = src.Height,
                            });
                            context.Recorder.Dispatch((dst.Width + 7) / 8, (dst.Height + 7) / 8);
                        });
                    });
                }

                bloomResult = bloomUp;
            }
        }

        if (settings.DebugDraw is { IsEmpty: false } debug)
        {
            (ulong lineAddress, int lineCount, ulong triangleAddress, int triangleCount) = _debugDraw.Upload(frame, debug, camera.Position);
            graph.AddPass("Debug draw", PassType.Graphics, pass =>
            {
                pass.ReadDepth(depth);
                pass.WriteColor(hdrForTonemap); // over the lit scene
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

        float tonemapBloomIntensity = bloomMips > 0 ? bloomIntensity : 0f;
        graph.AddPass("Tonemap", PassType.Graphics, pass =>
        {
            pass.ReadSampled(hdrForTonemap);
            if (bloomMips > 0)
            {
                pass.ReadSampled(bloomResult, SubresourceRange.Mip(0));
            }

            pass.WriteColor(output, Vector4.Zero);
            pass.Execute(context =>
            {
                uint bloomIndex = bloomMips > 0 ? context.Image(bloomResult, SubresourceRange.Mip(0)).SampledIndex : 0u;
                context.Recorder.BindPipeline(TonemapPipeline(targetFormat));
                context.Recorder.PushConstants(new GpuTonemapPush
                {
                    Texture = context.Image(hdrForTonemap).SampledIndex,
                    Sampler = _clampSamplerIndex,
                    Tonemapper = (uint)settings.Tonemapper,
                    BloomTexture = bloomIndex,
                    BloomSampler = _linearClampSamplerIndex,
                    BloomIntensity = tonemapBloomIntensity,
                });
                context.Recorder.Draw(3);
            });
        });

        overlay?.AddPasses(graph, output, frame);
        graph.Execute(frame);
        if (giPlan is not null)
        {
            FinishGi(giPlan);
        }

        if (pyramid is not null)
        {
            pyramid.State = ImageState.ShaderRead;
            _pyramidValid = true;
            _pyramidCameraPosition = camera.Position;
            _pyramidViewProj = viewProjUnjittered;
        }

        if (historyWriteBuffer is not null)
        {
            historyWriteBuffer.State = ImageState.ShaderRead;
            _prevCameraPosition = camera.Position;
            _prevUnjitteredViewProj = viewProjUnjittered;
            _taaWriteIndex = 1 - _taaWriteIndex;
            _taaHistoryValid = true;
            _taaFrameIndex++;
        }

        LastPlan = graph.Plan;

        // The GPU's counts of this frame are read back when the slot is next used; what is known now (and what the CPU culled and drew) waits with them.
        var counts = new FrameCounts { TwoPhases = twoPhases, Ranges = pathTracing ? 0 : _ranges.Count, Views = viewWeights.Length > 0 ? _cullViews.Count : 0, ViewWeights = viewWeights, Ranged = pathTracing ? 0 : _ranges.Instances, BlendDrawn = draws, BlendCulled = blendCulled, Valid = true };
        _pendingCounts[slot] = counts;
        _lastCounts = counts;
        _lastSlot = slot;
        LastStats = new RenderStats(_publishedCounts.Draws, lightCount, rebuild ? ClusterGrid.Total : 0, graph.Plan!.LivePassCount, _publishedCounts.Culled, _publishedCounts.ShadowDraws, _publishedCounts.Occluded, _textures.Value.Stats, _gather.Models, pathTracing ? _pathSamples : 0, _giStats);
        Profiler.Plot(s_drawsPlot, _publishedCounts.Draws);
        Profiler.Plot(s_culledPlot, _publishedCounts.Culled);
        Profiler.Plot(s_lightsPlot, lightCount);
    }

    /// <summary>The seconds since the previous frame that adapted the exposure (0.25 at most, so a stall does not make the exposure jump), for the adaptation of auto-exposure.</summary>
    private float MeasureDeltaTime(bool autoExposure)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float seconds = _lastExposureTicks == 0 || !_exposureValid ? 1f / 60f : (float)System.Diagnostics.Stopwatch.GetElapsedTime(_lastExposureTicks, now).TotalSeconds;
        _lastExposureTicks = autoExposure ? now : 0;
        return Math.Clamp(seconds, 0f, 0.25f);
    }

    /// <summary>1 / <paramref name="scale"/>, kept finite for a scale of zero (a flattened object has no meaningful normal anyway).</summary>
    private static float SafeInverse(float scale) => 1f / (MathF.Abs(scale) < 1e-6f ? (scale < 0f ? -1e-6f : 1e-6f) : scale);

    /// <summary>
    /// Makes the forward pass that traces rays (the <c>WEFT_RT</c> variant of <c>forward.slang</c>: ray-traced shadows and reflections) the first time a frame asks for it, and says whether it can be drawn with. It compiles on
    /// the calling thread that one time (the shader cache keeps the code for the next run, and an import ahead of time has it already). Without it (a device that cannot trace rays, or a variant that does not compile:
    /// logged once) the frame has the shadow maps and the environment's reflections.
    /// </summary>
    private bool EnsureRayForwardPipelines()
    {
        if (_forwardRtFailed || !_device.SupportsRayQuery)
        {
            return false;
        }

        if (_forwardRt is null)
        {
            try
            {
                var defines = new Dictionary<string, string> { [RayDefine] = "1" };
                _forwardRt = new ReloadablePipelines<ForwardPipelines>(_shaders, "Forward pipelines (ray tracing)", ["shaders://forward.slang"], scope =>
                {
                    CompiledShader forward = _shaders.Load("shaders://forward.slang", defines, _device.ShaderBackend);
                    return ForwardPipelines.Create(_device, scope, forward.Code("forwardVs"), forward.Code("forwardFs"), " (ray tracing)");
                });
            }
            catch (Exception e) when (e is ShaderCompileException or InvalidOperationException)
            {
                _forwardRtFailed = true;
                Log.Error("Rendering", $"Ray tracing: the forward pass that traces rays did not build, the shadow maps and the environment's reflections are used: {e.Message}");
                return false;
            }
        }

        return true;
    }

    /// <summary>Makes the ray-traced ambient occlusion's pipeline the first time a frame asks for it, and says whether it can be run. Without it (a variant that does not compile: logged once) GTAO is what runs.</summary>
    private bool EnsureRtAoPipelines()
    {
        if (_rtAoFailed || !_device.SupportsRayQuery)
        {
            return false;
        }

        if (_rtAo is null)
        {
            try
            {
                _rtAo = new ReloadablePipelines<RtAoPipelines>(_shaders, "Ray-traced AO pipelines", ["shaders://rt_ao.slang"], scope =>
                {
                    CompiledShader rtAo = _shaders.Load("shaders://rt_ao.slang", backend: _device.ShaderBackend);
                    return new RtAoPipelines(scope.Add(_device.CreateComputePipeline(rtAo.Code("computeRtAo"), "Compute RT AO")));
                });
            }
            catch (Exception e) when (e is ShaderCompileException or InvalidOperationException)
            {
                _rtAoFailed = true;
                Log.Error("Rendering", $"Ray tracing: the ray-traced ambient occlusion did not build, GTAO is used: {e.Message}");
                return false;
            }
        }

        return true;
    }

    /// <summary>The preprocessor define of the variant of <c>forward.slang</c> that traces rays (the engine's <c>forward.slang.wimp</c> lists it for the import).</summary>
    internal const string RayDefine = "WEFT_RT";

    /// <summary>
    /// The passes that keep ray tracing's acceleration structures up to date: "Build BLAS" records the bottom-level structures of the meshes drawn for the first time (under the frame's triangle budget), "Update skinned BLAS"
    /// builds or refits the ones of the skinned meshes from this frame's skinned vertices (after the "Skinning" pass wrote them), "TLAS instances" writes one instance record for every mesh instance of the frame (the whole
    /// frame, not what the camera sees: a ray leaves the screen), and "Build TLAS" builds this slot's top-level structure from them. Returns the graph's handle of the top-level structure, which the passes that trace read.
    /// </summary>
    private BufferHandle AddRayTracingPasses(RenderGraph graph, Frame frame, int slot, GpuBuffer instances, int instanceCount, int activeInstances, BufferHandle skinnedVertices)
    {
        RayTracingScene rt = _rayTracing!;
        ulong alignment = _device.AccelerationStructureScratchAlignment;
        AccelerationStructure tlas = rt.PrepareTlas(frame, slot, instanceCount);

        BlasBuild[] builds = [.. rt.Pending];
        if (builds.Length > 0)
        {
            ulong[] offsets = new ulong[builds.Length];
            ulong scratchBytes = rt.ScratchLayout(offsets);
            BufferHandle blasScratch = graph.CreateBuffer("BLAS scratch", BitOperations.RoundUpToPowerOf2(scratchBytes + alignment), BufferUsage.Storage);
            graph.AddPass("Build BLAS", PassType.Compute, pass =>
            {
                pass.WriteAccelerationStructure(blasScratch);
                pass.NoCull(); // the structures are written to memory the graph does not track
                pass.Execute(context =>
                {
                    ulong start = AlignUp(context.Buffer(blasScratch).Address, alignment);
                    var placed = new BlasBuild[builds.Length];
                    for (int i = 0; i < builds.Length; i++)
                    {
                        placed[i] = builds[i] with { ScratchAddress = start + offsets[i] };
                    }

                    context.Recorder.BuildBlas(placed);
                });
            });
        }

        BlasBuild[] skinned = [.. rt.SkinnedPending];
        if (skinned.Length > 0)
        {
            ulong[] offsets = new ulong[skinned.Length];
            ulong scratchBytes = rt.ScratchLayout(rt.SkinnedPending, offsets);
            BufferHandle skinnedScratch = graph.CreateBuffer("Skinned BLAS scratch", BitOperations.RoundUpToPowerOf2(scratchBytes + alignment), BufferUsage.Storage);
            graph.AddPass("Update skinned BLAS", PassType.Compute, pass =>
            {
                if (skinnedVertices.IsValid)
                {
                    pass.ReadAccelerationStructureInput(skinnedVertices);   // after "Skinning" wrote them
                }

                pass.WriteAccelerationStructure(skinnedScratch);
                pass.NoCull();
                pass.Execute(context =>
                {
                    // The structures are the same ones from one frame to the next, and the frames before this one that are still running trace against them: they finish before the refit begins.
                    context.Recorder.AccelerationStructureBarrier(afterShaders: true);
                    ulong start = AlignUp(context.Buffer(skinnedScratch).Address, alignment);
                    var placed = new BlasBuild[skinned.Length];
                    for (int i = 0; i < skinned.Length; i++)
                    {
                        placed[i] = skinned[i] with { ScratchAddress = start + offsets[i] };
                    }

                    context.Recorder.BuildBlas(placed);
                });
            });
        }

        uint capacity = BitOperations.RoundUpToPowerOf2(Math.Max((uint)instanceCount, 64u));
        BufferHandle records = graph.CreateBuffer("TLAS instances", (ulong)capacity * AccelerationStructure.InstanceBytes, BufferUsage.Storage | BufferUsage.AccelerationStructureInput);
        BufferHandle tlasScratch = graph.CreateBuffer("TLAS scratch", BitOperations.RoundUpToPowerOf2(tlas.BuildScratchBytes + alignment), BufferUsage.Storage);
        BufferHandle structure = graph.ImportBuffer("TLAS", tlas.Storage, BufferState.AccelerationStructureRead, BufferState.AccelerationStructureRead, output: true);

        graph.AddPass("TLAS instances", PassType.Compute, pass =>
        {
            pass.Write(records);
            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(_tlasInstances!.Current.Instances);
                context.Recorder.PushConstants(new GpuTlasPush { Instances = instances.Address, Output = context.Buffer(records).Address, Count = (uint)instanceCount });
                context.Recorder.Dispatch(((uint)instanceCount + 63) / 64);
            });
        });

        graph.AddPass("Build TLAS", PassType.Compute, pass =>
        {
            pass.ReadAccelerationStructureInput(records);
            pass.WriteAccelerationStructure(tlasScratch);
            pass.WriteAccelerationStructure(structure);
            pass.Execute(context =>
            {
                // The bottom-level structures built just before, and those of earlier frames, are finished before this build refers to them.
                context.Recorder.AccelerationStructureBarrier();
                context.Recorder.BuildTlas(tlas, context.Buffer(records).Address, (uint)instanceCount, AlignUp(context.Buffer(tlasScratch).Address, alignment));
            });
        });

        _rayTracingStats = new RayTracingStats(builds.Length + rt.SkinnedRebuilt, rt.PendingTriangles, rt.Deferred, instanceCount, activeInstances, _device.AccelerationStructureBytes, rt.SkinnedUpdated, rt.SkinnedPending.Count);
        return structure;
    }

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>
    /// What ray tracing's acceleration structures did in the last frame that built them (all zero when ray tracing is off or the device cannot trace rays).
    /// </summary>
    public RayTracingStats RayTracingStats => _rayTracingStats;

    /// <summary>For tests: whether the last frame drew its forward pass with the variant that traces rays (<see cref="RayDefine"/>), and whether the variant was ever made.</summary>
    internal bool LastFrameUsedRayForward { get; private set; }

    internal bool RayForwardBuilt => _forwardRt is not null;

    /// <summary>The top-level acceleration structure of a frame slot, for tests and the passes of later steps; null when no frame has built one.</summary>
    internal AccelerationStructure? RayTracingStructure(int slot) => _rayTracing?.Tlas(slot);

    /// <summary>The most triangles of new bottom-level structures a frame builds (tests lower it); 0 when ray tracing has not started.</summary>
    internal long RayTracingTrianglesPerFrame
    {
        get => _rayTracing?.TrianglesPerFrame ?? RayTracingScene.DefaultTrianglesPerFrame;
        set => (_rayTracing ??= new RayTracingScene(_device, _instanceBuffers.Length)).TrianglesPerFrame = value;
    }

    /// <summary>
    /// Adds the passes that clear the draw counts and cull the instances against every one of <paramref name="views"/> into the commands; returns what the draw passes read.
    /// View v's commands are those of the layout (<see cref="DrawRanges"/>) shifted by v times the commands of all the ranges, and its counters those of the ranges shifted by v times their number. With
    /// <paramref name="occlusion"/> in two phases the commands and counters have one more view, after the others (the second phase's), and the counters one more number, after those (what the second phase found
    /// hidden); the camera's view then tests against the pyramid and marks what it hides in a buffer with a number for every instance.
    /// </summary>
    private CullHandles AddCullPasses(RenderGraph graph, Frame frame, int slot, ulong frameAddress, ReadOnlySpan<GpuCullView> views, bool cullEnabled, int instanceCount, in OcclusionPlan occlusion, ImageHandle pyramid)
    {
        bool countFromGpu = UseDrawIndirectCount;
        bool twoPhases = occlusion.TwoPhases;
        ReadOnlySpan<DrawRanges.Range> ranges = _ranges.Ranges;
        int cameraAndShadowViews = views.Length;
        int viewCount = cameraAndShadowViews + (twoPhases ? 1 : 0);

        FrameAllocation cullData;
        FrameAllocation table;
        using (Profiler.Zone(s_layoutZone))
        {
            // What the GPU needs of a range: where its commands start and how many instances it was given.
            table = frame.Allocate(ranges.Length * sizeof(GpuCullRange), 16);
            var gpuRanges = (GpuCullRange*)table.Memory;
            for (int i = 0; i < ranges.Length; i++)
            {
                gpuRanges[i] = new GpuCullRange { FirstCommand = ranges[i].FirstCommand, Capacity = ranges[i].Capacity };
            }

            FrameAllocation viewMemory = frame.Allocate(views.Length * sizeof(GpuCullView), 16);
            views.CopyTo(new Span<GpuCullView>(viewMemory.Memory, views.Length));

            cullData = frame.Allocate(sizeof(GpuCullData), 16);
            *(GpuCullData*)cullData.Memory = OcclusionData(new GpuCullData
            {
                Views = viewMemory.Address,
                Ranges = table.Address,
                InstanceCount = (uint)instanceCount,
                ViewCount = (uint)views.Length,
                RangeCount = (uint)ranges.Length,
                TotalCommands = _ranges.TotalCommands,
                CullEnabled = cullEnabled ? 1u : 0u,
                Occlusion = twoPhases ? 1u : 0u,
            }, occlusion);
        }

        int counterCount = (viewCount * ranges.Length) + 1;
        GpuBuffer readback = DrawCountReadback(frame, slot, counterCount);
        BufferHandle commands = graph.CreateBuffer("Draw commands", _ranges.CommandBytes(viewCount), BufferUsage.Storage | BufferUsage.Indirect);
        BufferHandle counts = graph.CreateBuffer("Draw counts", _ranges.CounterBytes(viewCount), BufferUsage.Storage | BufferUsage.Indirect);
        BufferHandle marks = twoPhases ? graph.CreateBuffer("Occlusion marks", BitOperations.RoundUpToPowerOf2((uint)Math.Max(instanceCount, 16)) * sizeof(uint), BufferUsage.Storage) : default;

        graph.AddPass("Clear draw counts", PassType.Transfer, pass =>
        {
            pass.CopyTo(counts);
            if (!countFromGpu)
            {
                pass.CopyTo(commands);
            }

            pass.Execute(context =>
            {
                context.Recorder.FillBuffer(context.Buffer(counts));
                if (!countFromGpu)
                {
                    context.Recorder.FillBuffer(context.Buffer(commands));
                }
            });
        });

        graph.AddPass("Cull", PassType.Compute, pass =>
        {
            pass.ReadWrite(counts);
            if (countFromGpu)
            {
                pass.Write(commands);
            }
            else
            {
                pass.ReadWrite(commands);
            }

            if (twoPhases)
            {
                pass.Write(marks);
                pass.ReadSampled(pyramid);
            }

            pass.Execute(context =>
            {
                var data = (GpuCullData*)cullData.Memory;
                data->Commands = context.Buffer(commands).Address;
                data->Counters = context.Buffer(counts).Address;
                if (twoPhases)
                {
                    data->Marks = context.Buffer(marks).Address;
                    data->Pyramid = context.Image(pyramid).SampledIndex;
                }

                context.Recorder.BindPipeline(_cull.Current.Cull);
                context.Recorder.PushConstants(new GpuCullPush { Frame = frameAddress, Data = cullData.Address });
                context.Recorder.Dispatch(((uint)instanceCount + 63) / 64, (uint)cameraAndShadowViews);
            });
        });

        return new CullHandles(commands, counts, marks, table.Address, readback, counterCount, cameraAndShadowViews, instanceCount);
    }

    /// <summary>Fills in what the cull pass needs to test the camera's view against the depth pyramid (and the second phase to test the instances again).</summary>
    private static GpuCullData OcclusionData(GpuCullData data, in OcclusionPlan occlusion)
    {
        if (occlusion.Pyramid is not { } pyramid || !occlusion.TwoPhases)
        {
            return data;
        }

        data.PyramidMips = pyramid.Levels;
        data.PyramidWidth = pyramid.Width;
        data.PyramidHeight = pyramid.Height;
        data.DepthWidth = pyramid.DepthWidth;
        data.DepthHeight = pyramid.DepthHeight;
        data.Params = new Vector4(occlusion.Near, OcclusionMath.Epsilon, 0f, 0f);
        data.ViewProj = occlusion.PreviousViewProj;
        data.CameraDelta = new Vector4(occlusion.CameraDelta, 0f);
        return data;
    }

    /// <summary>
    /// The cull pass's second phase: tests the instances the first marked as hidden against the pyramid of the depth the first phase drew, seen from this frame's camera, and lists those that are not hidden in
    /// <paramref name="targetView"/>; the instances that stay hidden are counted.
    /// </summary>
    private void AddCullOccluded(RenderGraph graph, Frame frame, ulong frameAddress, in CullHandles cull, in OcclusionPlan occlusion, ImageHandle pyramid, int targetView)
    {
        FrameAllocation cullData = frame.Allocate(sizeof(GpuCullData), 16);
        *(GpuCullData*)cullData.Memory = OcclusionData(new GpuCullData
        {
            Ranges = cull.RangeTable,
            InstanceCount = (uint)cull.Instances,
            ViewCount = (uint)(cull.Views + 1),
            RangeCount = (uint)_ranges.Count,
            TotalCommands = _ranges.TotalCommands,
            CullEnabled = 1,
            Occlusion = 1,
            TargetView = (uint)targetView,
            OccludedCounter = (uint)((cull.Views + 1) * _ranges.Count),
        }, occlusion with { PreviousViewProj = occlusion.ViewProj, CameraDelta = Vector3.Zero });

        BufferHandle commands = cull.Commands;
        BufferHandle counts = cull.Counts;
        BufferHandle marks = cull.Marks;
        int instances = cull.Instances;
        graph.AddPass("Cull occluded", PassType.Compute, pass =>
        {
            pass.Read(marks);
            pass.ReadWrite(counts);
            pass.ReadWrite(commands);
            pass.ReadSampled(pyramid);
            pass.Execute(context =>
            {
                var data = (GpuCullData*)cullData.Memory;
                data->Commands = context.Buffer(commands).Address;
                data->Counters = context.Buffer(counts).Address;
                data->Marks = context.Buffer(marks).Address;
                data->Pyramid = context.Image(pyramid).SampledIndex;
                context.Recorder.BindPipeline(_cull.Current.Occluded);
                context.Recorder.PushConstants(new GpuCullPush { Frame = frameAddress, Data = cullData.Address });
                context.Recorder.Dispatch(((uint)instances + 63) / 64);
            });
        });
    }

    /// <summary>The counters of all the views, copied to the slot's host-visible buffer for the statistics (after every pass that counts).</summary>
    private static void AddReadCounts(RenderGraph graph, in CullHandles cull)
    {
        BufferHandle counts = cull.Counts;
        GpuBuffer readback = cull.Readback;
        int counterCount = cull.CounterCount;
        BufferHandle counted = graph.ImportBuffer("Draw counts readback", readback, BufferState.TransferDestination, BufferState.TransferDestination, output: true);
        graph.AddPass("Read draw counts", PassType.Transfer, pass =>
        {
            pass.CopyFrom(counts);
            pass.CopyTo(counted);
            pass.Execute(context => context.Recorder.CopyBuffer(context.Buffer(counts), readback, (ulong)counterCount * sizeof(uint)));
        });
    }

    /// <summary>
    /// Adds the passes that make the depth pyramid from <paramref name="depth"/>, a level each (<c>hiz.slang</c>): the first reads every depth pixel its texel covers, the others the 2 x 2 texels above. Each level
    /// is a view of the one image, which the graph transitions on its own.
    /// </summary>
    private void AddPyramidPasses(RenderGraph graph, ImageHandle depth, ImageHandle pyramid, DepthPyramid pyramidImage, string name)
    {
        for (uint level = 0; level < pyramidImage.Levels; level++)
        {
            uint mip = level;
            graph.AddPass($"{name} {mip}", PassType.Compute, pass =>
            {
                if (mip == 0)
                {
                    pass.ReadSampled(depth);
                }
                else
                {
                    pass.ReadSampled(pyramid, SubresourceRange.Mip(mip - 1));
                }

                pass.WriteStorage(pyramid, SubresourceRange.Mip(mip));
                pass.Execute(context =>
                {
                    ResolvedImage source = mip == 0 ? context.Image(depth) : context.Image(pyramid, SubresourceRange.Mip(mip - 1));
                    ResolvedImage output = context.Image(pyramid, SubresourceRange.Mip(mip));
                    context.Recorder.BindPipeline(mip == 0 ? _hiz.Current.FromDepth : _hiz.Current.Downsample);
                    context.Recorder.PushConstants(new GpuHizPush
                    {
                        Source = source.SampledIndex,
                        Output = output.StorageIndex,
                        SourceWidth = source.Width,
                        SourceHeight = source.Height,
                        Width = output.Width,
                        Height = output.Height,
                    });
                    context.Recorder.Dispatch((output.Width + 7) / 8, (output.Height + 7) / 8);
                });
            });
        }
    }

    /// <summary>This slot's host-visible buffer the texture feedback is copied to, big enough for <paramref name="ids"/> entries (the streamer's ids only grow). A frame that used the one it replaces has finished and been read.</summary>
    private GpuBuffer FeedbackReadback(Frame frame, int slot, int ids)
    {
        ulong needed = Math.Max(16UL, BitOperations.RoundUpToPowerOf2((uint)ids)) * sizeof(uint);
        GpuBuffer? buffer = _feedbackReadback[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            buffer = _feedbackReadback[slot] = _device.CreateBuffer(needed, BufferUsage.TransferDestination, MemoryKind.Readback, $"Texture feedback {slot}");
        }

        return buffer;
    }

    /// <summary>This slot's buffer the counts of the cull pass are copied to, big enough for <paramref name="ranges"/> of them. A frame that used the one it replaces has finished and been read.</summary>
    private GpuBuffer DrawCountReadback(Frame frame, int slot, int ranges)
    {
        ulong needed = Math.Max(16UL, BitOperations.RoundUpToPowerOf2((uint)ranges)) * sizeof(uint);
        GpuBuffer? buffer = _drawCountReadback[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            buffer = _drawCountReadback[slot] = _device.CreateBuffer(needed, BufferUsage.TransferDestination, MemoryKind.Readback, $"Draw counts {slot}");
        }

        return buffer;
    }

    /// <summary>
    /// What a finished frame's draw statistics were: the commands the camera's view wrote are the opaque and masked draws that were seen (each is drawn in the depth prepass and in the forward pass, so counts twice, as a draw
    /// of those passes always did), the rest of its instances were culled; the commands of the shadow views are the draws into shadow maps (a local light's, once for each of its tiles); the blended draws the CPU culled and
    /// drew come with the frame. The slot's readback buffer must hold the frame's counts.
    /// </summary>
    private DrawCounts CompleteDrawCounts(int slot, in FrameCounts counts)
    {
        int survivors = 0;
        int shadowDraws = 0;
        int rescued = 0;
        int occluded = 0;
        if (counts.Ranges > 0)
        {
            int views = counts.Views + (counts.TwoPhases ? 1 : 0);
            byte[] bytes = _drawCountReadback[slot]!.Read(0, ((views * counts.Ranges) + 1) * sizeof(uint));
            for (int view = 0; view < views; view++)
            {
                int sum = 0;
                for (int i = 0; i < counts.Ranges; i++)
                {
                    sum += (int)BitConverter.ToUInt32(bytes, ((view * counts.Ranges) + i) * sizeof(uint));
                }

                if (view == 0)
                {
                    survivors = sum;
                }
                else if (view == counts.Views)
                {
                    rescued = sum;
                }
                else
                {
                    shadowDraws += sum * counts.ViewWeights![view];
                }
            }

            occluded = (int)BitConverter.ToUInt32(bytes, views * counts.Ranges * sizeof(uint));
        }

        return new DrawCounts((2 * (survivors + rescued)) + counts.BlendDrawn, counts.Ranged - survivors - rescued - occluded + counts.BlendCulled, shadowDraws, occluded);
    }

    /// <summary>
    /// Draws what the cull pass listed for one view: for each range of commands (the instances of one bucket, with their indices in one block of the geometry pool), the pipeline the pass has for the bucket, the block's index
    /// buffer, and one indirect draw, of as many commands as the cull pass wrote (or, when the count does not come from the GPU, of the range's capacity: the commands it did not write are zeroed, so draw nothing).
    /// <paramref name="view"/> is the view's number in the cull pass (0 for the camera); a nonzero <paramref name="viewProjAddress"/> is the address of the view-projection a shadow pass draws with (its push constants are
    /// <see cref="GpuShadowPush"/>, else <see cref="GpuDrawPush"/>). <paramref name="standardOpaque"/> and <paramref name="standardMask"/> are the pass's pipelines by cull mode, <paramref name="customOpaque"/> and
    /// <paramref name="customMask"/> pick a custom shader's.
    /// </summary>
    private void DrawIndirect(
        CommandRecorder recorder,
        ulong frameAddress,
        GpuBuffer commands,
        GpuBuffer counts,
        int view,
        ulong viewProjAddress,
        Pipeline[] standardOpaque,
        Pipeline[] standardMask,
        Func<CustomPipelines, Pipeline[]?>? customOpaque,
        Func<CustomPipelines, Pipeline[]?>? customMask)
    {
        Pipeline? bound = null;
        GpuBuffer? indices = null;
        bool countFromGpu = UseDrawIndirectCount;
        ReadOnlySpan<DrawRanges.Range> ranges = _ranges.Ranges;
        ulong commandBase = (ulong)view * _ranges.TotalCommands;
        ulong counterBase = (ulong)view * (ulong)ranges.Length;
        for (int i = 0; i < ranges.Length; i++)
        {
            ref readonly DrawRanges.Range range = ref ranges[i];
            if (range.Capacity == 0)
            {
                continue;
            }

            bool isMask = DrawBuckets.ClassOf(range.Bucket) == DrawClass.Mask;
            uint shader = DrawBuckets.CustomShaderOf(range.Bucket);
            Pipeline pipeline = PipelineOf(shader == 0 ? null : _customByNumber[(int)shader - 1], DrawBuckets.IsDoubleSided(range.Bucket), isMask ? standardMask : standardOpaque, isMask ? customMask : customOpaque);
            if (!ReferenceEquals(pipeline, bound))
            {
                recorder.BindPipeline(pipeline);
                if (viewProjAddress != 0)
                {
                    recorder.PushConstants(new GpuShadowPush { Frame = frameAddress, ViewProj = viewProjAddress });
                }
                else
                {
                    recorder.PushConstants(new GpuDrawPush { Frame = frameAddress });
                }

                bound = pipeline;
            }

            if (!ReferenceEquals(range.Indices, indices))
            {
                indices = range.Indices;
                recorder.BindIndexBuffer(indices);
            }

            ulong offset = (commandBase + range.FirstCommand) * DrawIndexedIndirectCommand.Size;
            if (countFromGpu)
            {
                recorder.DrawIndexedIndirectCount(commands, offset, counts, (counterBase + (ulong)i) * sizeof(uint), range.Capacity);
            }
            else
            {
                recorder.DrawIndexedIndirect(commands, offset, range.Capacity);
            }
        }
    }

    /// <summary>Draws <paramref name="draws"/> with the pipeline of their cull mode: <paramref name="standard"/>'s, or, for a draw whose material has a custom shader that is built, the one <paramref name="custom"/> picks from its pipelines (null when the pass has none for it).</summary>
    private static int DrawAll(CommandRecorder recorder, Pipeline[] standard, List<Draw> draws, ulong frameAddress, Func<CustomPipelines, Pipeline[]?>? custom = null)
    {
        Pipeline? bound = null;
        GpuBuffer? indices = null;
        foreach (Draw draw in draws)
        {
            Pipeline pipeline = PipelineOf(draw.Custom, draw.DoubleSided, standard, custom);
            if (!ReferenceEquals(pipeline, bound))
            {
                recorder.BindPipeline(pipeline);
                recorder.PushConstants(new GpuDrawPush { Frame = frameAddress });
                bound = pipeline;
            }

            // The indices of every model are in the geometry pool: one bind, again only when a draw is in another block of it.
            if (!ReferenceEquals(draw.Indices, indices))
            {
                indices = draw.Indices;
                recorder.BindIndexBuffer(indices);
            }

            // The first instance is the draw's instance record (the vertex shader reads it).
            recorder.DrawIndexed(draw.IndexCount, 1, draw.FirstIndex, 0, draw.Instance);
        }

        return draws.Count;
    }

    /// <summary>The number of a custom shader's pipelines among those the frame uses (<see cref="DrawBuckets.BucketOf"/>): 0 for a draw without one, then 1, 2, ... in the order the frame meets them.</summary>
    private uint CustomShaderNumber(CustomPipelines? custom)
    {
        if (custom is null)
        {
            return 0;
        }

        if (!_customBuckets.TryGetValue(custom, out uint number))
        {
            number = (uint)_customBuckets.Count + 1;
            _customBuckets[custom] = number;
            _customByNumber.Add(custom);
        }

        return number;
    }

    private static Pipeline PipelineOf(CustomPipelines? shader, bool doubleSided, Pipeline[] standard, Func<CustomPipelines, Pipeline[]?>? custom) =>
        ((shader is not null ? custom?.Invoke(shader) : null) ?? standard)[doubleSided ? 1 : 0];

    private Pipeline TonemapPipeline(PixelFormat format)
    {
        lock (_targetFormats)
        {
            _targetFormats.Add(format);
        }

        return _tonemap.Current.For(format);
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
        _pool.Dispose();
        _textures.Dispose();
        _geometry.Dispose();
        _clusters.Dispose();
        _cull.Dispose();
        _hiz.Dispose();
        _pyramid?.Dispose();
        _pyramid = null;
        _depth.Dispose();
        _shadow.Dispose();
        _forward.Dispose();
        _forwardRt?.Dispose();
        _rtAo?.Dispose();
        _gi?.Dispose();
        foreach (GiVolumeState state in _giStates.Values)
        {
            state.Dispose();
        }

        _pathTracer?.Dispose();
        _pathAccumulation?.Dispose();
        _customShaders.Dispose();
        _tonemap.Dispose();
        _exposure.Dispose();
        _gtao.Dispose();
        _taa.Dispose();
        _bloom.Dispose();
        _skinning.Dispose();
        _tlasInstances?.Dispose();
        _rayTracing?.Dispose();
        _exposureState.Dispose();
        _histogram.Dispose();
        _debugPipelines.Dispose();
        _debugDraw.Dispose();
        _sky?.Dispose();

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
        foreach (GpuBuffer? buffer in _clusterBounds.Concat(_clusterLights).Concat(_instanceBuffers).Concat(_skinnedVertices).Concat(_drawCountReadback).Concat(_feedbackReadback))
        {
            buffer?.Dispose();
        }
    }
}
