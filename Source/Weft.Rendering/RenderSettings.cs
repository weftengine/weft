using System;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Rendering.Graph;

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

    /// <summary>Gives each draw a colour of its own: each cluster of a mesh drawn by clusters (Docs/engine/graphics/cluster-lod.md), each mesh instance of the others.</summary>
    Clusters = 5,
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

    /// <summary>
    /// How large, in pixels, the error of a mesh's levels of detail may look before a finer level is drawn (Docs/engine/graphics/cluster-lod.md): the meshes imported with levels of detail are drawn by clusters, each
    /// at the coarsest level whose error, seen from the camera, is at most this. The default is 1 (a change of shape under a pixel); 0 draws every mesh whole, as it was imported. The shadow views draw what the camera's
    /// choice is.
    /// </summary>
    public float ClusterErrorPixels { get; set; } = 1f;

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

    /// <summary>
    /// Constant depth bias of the receiver when it samples a shadow map. For the sun it is a part of the width a cascade covers, so it does not depend on how high the world reaches; for spot and point lights it is added to the
    /// reverse-Z depth of the tile.
    /// </summary>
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

    /// <summary>
    /// Whether particle effects are drawn (<see cref="ParticleEmitter"/>; the player setting <c>graphics.particles</c>). On by default. Off, they still play (an effect that is turned on again is where it would have been) and nothing of them is drawn.
    /// </summary>
    public bool Particles { get; set; } = true;

    /// <summary>
    /// How many particles all the playing effects may have alive at once, in all (the size of the pool the particles are kept in), 524288 by default. An effect that does not fit in what is left of it is not drawn, with a warning.
    /// </summary>
    public int ParticleBudget { get; set; } = 524288;

    /// <summary>
    /// A dev tool, off by default (the dev overlay's "GI probes"): every probe of the active volumes is drawn as a small sphere where relocation put it, shaded by the irradiance it holds; a probe that moved has a magenta rim.
    /// It draws only where global illumination runs.
    /// </summary>
    public bool GiDebugProbes { get; set; }

    /// <summary>With <see cref="GiDebugProbes"/>: the probes that are inactive are drawn too, as small grey spheres (they are left out otherwise).</summary>
    public bool GiDebugInactive { get; set; }

    /// <summary>Linear multiplier for the upsampled bloom contribution added before tone mapping.</summary>
    public float BloomIntensity { get; set; } = 0.04f;

    /// <summary>Luminance threshold above which pixels contribute to bloom (0 disables thresholding).</summary>
    public float BloomThreshold { get; set; } = 1f;

    /// <summary>Width of the soft transition knee around <see cref="BloomThreshold"/> in [0, 1].</summary>
    public float BloomSoftKnee { get; set; } = 0.5f;

    /// <summary>White-balance colour temperature in [-1, 1]: positive warms the picture, negative cools it, 0 is neutral.</summary>
    public float Temperature { get; set; }

    /// <summary>White-balance tint in [-1, 1]: positive shifts towards magenta, negative towards green, 0 is neutral.</summary>
    public float Tint { get; set; }

    /// <summary>Contrast around mid grey (0.18) in [-1, 1]: exponent is <c>1 + Contrast</c> (at least 0.01); 0 is neutral.</summary>
    public float Contrast { get; set; }

    /// <summary>Per-channel shadow lift in [-1, 1] added in linear light (<c>0.18 * Lift</c>); zero is neutral.</summary>
    public Vector3 Lift { get; set; }

    /// <summary>Per-channel midtone gamma in [-1, 1]: applied as <c>pow(c, 1 / (1 + Gamma))</c> with <c>1 + Gamma</c> at least 0.1; zero is neutral.</summary>
    public Vector3 Gamma { get; set; }

    /// <summary>Per-channel highlight gain in [-1, 1]: multiplies linear light by <c>1 + Gain</c>; zero is neutral.</summary>
    public Vector3 Gain { get; set; }

    /// <summary>Colour saturation in [-1, 1]: blends from Rec.709 luminance by <c>1 + Saturation</c>; -1 is black and white, 0 is neutral.</summary>
    public float Saturation { get; set; }

    /// <summary>Corner darkening strength in [0, 1], following the shape of the picture: 0 is off, 1 makes the corners black.</summary>
    public float Vignette { get; set; }

    /// <summary>Width of the vignette falloff in (0, 1]; 0.5 by default.</summary>
    public float VignetteSoftness { get; set; } = 0.5f;

    /// <summary>Colour lookup table applied after tone mapping and sRGB encoding; null applies no LUT.</summary>
    public ColorLutData? Lut { get; set; }

    /// <summary>Blends out <see cref="Lut"/> in [0, 1]: 0 applies the LUT in full, 1 leaves the picture as it was.</summary>
    public float LutFade { get; set; }

    /// <summary>Per-frame film grain strength in [0, 1], applied after tone mapping and sRGB encoding and weaker in bright areas; 0 is off.</summary>
    public float Grain { get; set; }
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
/// <c>LodClusters</c> and <c>LodTriangles</c> are the clusters, and their triangles, that the camera drew of the meshes drawn by clusters (Docs/engine/graphics/cluster-lod.md); each cluster is also a draw of
/// <c>Draws</c> (twice, like an instance), and a mesh drawn by clusters is never counted in <c>Culled</c> or <c>Occluded</c>. They come from the GPU like <c>Draws</c>.
/// <c>TerrainPatches</c> is the patches of terrain the camera's view drew this frame (all the terrains', each of 32 x 32 quads: Docs/engine/terrain.md) and <c>TerrainCapped</c> whether the selection had to shrink the ranges of the levels to keep to its cap on patches.
/// <c>Particles</c> is the particles alive (counted by the GPU, read back like <c>Draws</c>: those of an earlier frame), <c>ParticleInstances</c> the effect instances that have their particles in the pool and <c>ParticlesDropped</c> those left out because the pool is full: both are this frame's.
/// </summary>
public sealed record RenderStats(int Draws, int Lights, int ClustersBuilt, int PassesRun, int Culled = 0, int ShadowDraws = 0, int Occluded = 0, TextureStreamStats Textures = default, ModelLibraryStats Models = default, int PathTracerSamples = 0, GiStats Gi = default, int LodClusters = 0, long LodTriangles = 0, int Particles = 0, int ParticleInstances = 0, int ParticlesDropped = 0, int TerrainPatches = 0, bool TerrainCapped = false);
