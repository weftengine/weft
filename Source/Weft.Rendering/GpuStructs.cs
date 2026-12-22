using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Weft.Rendering;

// The structs the shaders read through pointers (Shaders/common.slang). Their sizes and field offsets are checked by tests.

[StructLayout(LayoutKind.Sequential)]
public struct UInt4(uint x, uint y, uint z, uint w)
{
    public uint X = x;
    public uint Y = y;
    public uint Z = z;
    public uint W = w;
}

/// <summary>Two rows of the transform of each of the material's texture slots (<c>SLOT_*</c> in <c>common.slang</c>).</summary>
[InlineArray(26)]
public struct TextureTransforms
{
    private Vector4 _element;
}

/// <summary>The bits of <see cref="GpuInstance.Flags"/> (<c>INSTANCE_*</c> in <c>common.slang</c>). The class of the draw is in the two lowest: none set is opaque.</summary>
public static class GpuInstanceFlags
{
    /// <summary>Alpha-masked: the fragment shader discards by the material's cutoff.</summary>
    public const uint Mask = 1;

    /// <summary>Alpha-blended: drawn far to near after the opaque and masked ones.</summary>
    public const uint Blend = 2;

    /// <summary>Drawn without culling back faces.</summary>
    public const uint DoubleSided = 4;

    /// <summary>The vertices are the skinned ones of this frame (they are already in world orientation, and no pass culls the draw).</summary>
    public const uint Skinned = 8;
}

/// <summary>
/// One mesh instance of the frame, everything a draw and the GPU's culling read: where it is, the box around it, where its vertices, indices and materials are, and how it is drawn.
/// The renderer writes the whole buffer every frame. 224 bytes, a multiple of 16, the same layout as <c>Instance</c> in <c>common.slang</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuInstance
{
    public Matrix4x4 World;

    /// <summary>transpose(inverse(World)): the matrix that carries normals along, for row vectors.</summary>
    public Matrix4x4 NormalMatrix;

    /// <summary>xyz: the center of the box around the mesh instance, relative to the camera (as <see cref="World"/>'s translation is) and oriented like the world; w: unused.</summary>
    public Vector4 BoxCenter;

    /// <summary>xyz: the half sizes of that box along the world's axes; w: unused.</summary>
    public Vector4 BoxExtents;

    /// <summary>The device address of the vertices <see cref="VertexOffset"/> is in: the model's, or for a skinned mesh instance this frame's skinned vertices.</summary>
    public ulong Vertices;

    /// <summary>The device address of the materials <see cref="Material"/> is in: the model's, or the override's.</summary>
    public ulong Materials;

    /// <summary>Added to a vertex's number (<c>SV_VertexID</c>, which is the index) to find it in <see cref="Vertices"/>.</summary>
    public uint VertexOffset;

    /// <summary>The material in <see cref="Materials"/>.</summary>
    public uint Material;

    /// <summary>The first of the draw's indices in the geometry pool's index buffer (the block the model is in).</summary>
    public uint FirstIndex;

    public uint IndexCount;

    /// <summary><see cref="GpuInstanceFlags"/>.</summary>
    public uint Flags;

    /// <summary>The pipeline state the draw needs (class, cull mode and custom shader), see <c>DrawBuckets</c>: draws with the same bucket can share one indirect draw list.</summary>
    public uint Bucket;

    /// <summary>The draw's entry in the cull pass's table of command ranges (<see cref="GpuCullRange"/>), or <see cref="NoRange"/> for a draw the GPU does not cull and list (a blended one, or one without indices).</summary>
    public uint Range;
    public uint Pad1;

    /// <summary>
    /// The device address of the bottom-level acceleration structure of the mesh (<see cref="AccelerationStructure.Address"/>), which ray tracing builds the frame's top-level structure from; 0 when the frame traces no
    /// rays, or the mesh has no structure this frame (not built yet, or skinned).
    /// </summary>
    public ulong Blas;

    /// <summary>
    /// The device address of the geometry pool block's index buffer the mesh's indices are in (<see cref="FirstIndex"/> counts from its start, in indices, and the indices count from <see cref="VertexOffset"/>): what a ray query's
    /// hit reads the triangle's vertices through (<c>rt.slang</c>, alpha-tested shadow casters). 0 when the frame traces no rays.
    /// </summary>
    public ulong Indices;

    /// <summary><see cref="Range"/> of a draw that is not in a range (<c>NO_RANGE</c> in <c>common.slang</c>).</summary>
    public const uint NoRange = 0xFFFFFFFF;
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuMaterial
{
    public Vector4 BaseColor;

    /// <summary>xyz: emissive; w: metallic.</summary>
    public Vector4 EmissiveMetallic;

    /// <summary>x: roughness; y: normal scale; z: occlusion strength; w: alpha cutoff.</summary>
    public Vector4 Shading;
    public UInt4 Textures0;

    /// <summary>x: the emissive texture; y: the flags (<c>FLAG_*</c> in <c>common.slang</c>); z, w: unused.</summary>
    public UInt4 Textures1;
    public UInt4 Samplers0;
    public UInt4 Samplers1;

    /// <summary>KHR_materials_clearcoat: x: the factor; y: the roughness; z: the scale of the clearcoat normal map; w: unused.</summary>
    public Vector4 Clearcoat;

    /// <summary>KHR_materials_sheen: xyz: the colour factor; w: the roughness factor.</summary>
    public Vector4 Sheen;

    /// <summary>KHR_materials_specular: xyz: the colour factor; w: the factor.</summary>
    public Vector4 Specular;

    /// <summary>x: the index of refraction (KHR_materials_ior); y: the anisotropy strength; z, w: the cosine and sine of its rotation (KHR_materials_anisotropy).</summary>
    public Vector4 Layers;

    /// <summary>The bindless indices of the clearcoat, clearcoat roughness, clearcoat normal and sheen colour textures.</summary>
    public UInt4 Textures2;

    /// <summary>The sheen roughness, specular, specular colour and anisotropy textures.</summary>
    public UInt4 Textures3;
    public UInt4 Samplers2;
    public UInt4 Samplers3;
    public TextureTransforms Transforms;

    /// <summary>The stream ids (see <c>TextureStreamer</c>) of the textures of slots 0 to 3; 0 is a texture that is not streamed, or one the feedback does not watch.</summary>
    public UInt4 StreamIds0;

    /// <summary>The stream ids of slots 4 to 7.</summary>
    public UInt4 StreamIds1;

    /// <summary>The stream ids of slots 8 to 11.</summary>
    public UInt4 StreamIds2;

    /// <summary>The stream id of slot 12; the others are unused.</summary>
    public UInt4 StreamIds3;

    /// <summary>The size of level 0 of the streamed texture of slots 0 to 3, each as width in the low 16 bits and height in the high 16 (what the texture's own image may not have: its top levels may not be resident).</summary>
    public UInt4 StreamSizes0;

    /// <summary>The same for slots 4 to 7.</summary>
    public UInt4 StreamSizes1;

    /// <summary>The same for slots 8 to 11.</summary>
    public UInt4 StreamSizes2;

    /// <summary>The same for slot 12; the others are unused.</summary>
    public UInt4 StreamSizes3;
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuLight
{
    /// <summary>xyz: world position; w: the radius beyond which the light is zero.</summary>
    public Vector4 PositionRadius;

    /// <summary>xyz: color times intensity; w: 0 for a point light, 1 for a spot light.</summary>
    public Vector4 ColorType;

    /// <summary>xyz: the direction a spot light shines; w: cosine of its outer cone angle.</summary>
    public Vector4 DirectionCone;

    /// <summary>x: 1 / (cos inner - cos outer); y: -cos outer * x; z: base entry in <c>LocalShadows</c> (negative if unshadowed).</summary>
    public Vector4 Spot;
}

/// <summary>One directional shadow cascade (<c>ShadowCascade</c> in <c>common.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuShadowCascade
{
    /// <summary>Row-major camera-relative light view-projection matrix.</summary>
    public Matrix4x4 ViewProj;

    /// <summary>x: view-space split far distance; y: world-space texel size; z: normal bias (texels); w: reverse-Z depth bias.</summary>
    public Vector4 Params;
}

/// <summary>One local (spot or point-face) shadow tile in the atlas (<c>LocalShadow</c> in <c>common.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuLocalShadow
{
    /// <summary>Row-major camera-relative light view-projection matrix.</summary>
    public Matrix4x4 ViewProj;

    /// <summary>xy: tile origin in normalized atlas UVs; zw: tile scale in normalized atlas UVs.</summary>
    public Vector4 AtlasRect;

    /// <summary>x: world texel scale per unit distance; y: normal bias (texels); z: reverse-Z depth bias; w: 1 for point face, 0 for spot.</summary>
    public Vector4 Params;
}

/// <summary>Push constants for rendering into a directional cascade or local shadow atlas tile. The instance is the draw's first instance (see <see cref="GpuDrawPush"/>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuShadowPush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>Pointer to the cascade or local tile's view-projection matrix.</summary>
    public ulong ViewProj;
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuFrameData
{
    public Matrix4x4 View;
    public Matrix4x4 Proj;
    public Matrix4x4 ViewProj;
    public Vector4 CameraPosition;
    public Vector4 Screen;
    public Vector4 ClusterParams;

    /// <summary>x: the light count; y: the debug view; z: the frame's number (varies the pixels the texture feedback samples); w: the number of stream ids in the feedback buffer, 0 when no feedback is gathered.</summary>
    public UInt4 Counts;
    public Vector4 SunDirection;
    public Vector4 SunColor;
    public Vector4 AmbientSky;
    public Vector4 AmbientGround;
    public Vector4 ProjScale;
    public ulong Instances;
    public ulong Reserved2;   // the vertices and materials are per mesh instance, in GpuInstance

    /// <summary>
    /// The device address of the texture feedback buffer the forward pass writes (a <c>uint</c> for each stream id, see <c>TextureStreamer</c>); 0 when no feedback is gathered. <see cref="Counts"/> <c>z</c> is the frame's
    /// number (it varies which pixels are sampled) and <c>w</c> the number of ids; <see cref="PostMaps"/> <c>y</c> is the mask of the pixel hash: a pixel is sampled when its hash has no bit of it set.
    /// </summary>
    public ulong Feedback;
    public ulong Lights;
    public ulong ClusterBounds;
    public ulong ClusterLights;
    /// <summary>The nine spherical harmonic coefficients of the environment's irradiance (a <c>float4</c> each).</summary>
    public ulong Irradiance;

    /// <summary>The device address of the frame's top-level acceleration structure (<see cref="AccelerationStructure.Address"/>), which the forward pass's ray-traced shadows trace against; 0 when the frame has none.</summary>
    public ulong Tlas;

    /// <summary>x: the exposure the CPU chose (the factor the scene's luminance is multiplied by); y: the compensation; z: 1 to use the auto-exposure's, in <see cref="ExposureState"/>, instead.</summary>
    public Vector4 Exposure;

    /// <summary>The persistent buffer <c>exposure.slang</c> writes: x the exposure (without compensation), y the adapted EV100, z the scene's average luminance.</summary>
    public ulong ExposureState;

    /// <summary>The bindless index of the DFG table the BSDF's energy compensation reads (<c>dfg.slang</c>).</summary>
    public uint DfgTexture;

    /// <summary>The bindless index of the sampler it is read with.</summary>
    public uint DfgSampler;

    /// <summary>x: the prefiltered environment cube; y: its sampler; z: its mip count; w: 1 when the scene is lit by it, 0 by <see cref="AmbientSky"/> and <see cref="AmbientGround"/>.</summary>
    public UInt4 Environment;

    /// <summary>xyz: what the environment's values are multiplied by.</summary>
    public Vector4 EnvironmentScale;

    /// <summary>x: the cosine and y: the sine of the environment's turn about +Y.</summary>
    public Vector4 EnvironmentRotation;

    /// <summary>Pointer to the directional <see cref="GpuShadowCascade"/> array (four entries when enabled).</summary>
    public ulong ShadowCascades;

    /// <summary>Pointer to the <see cref="GpuLocalShadow"/> atlas entries for local lights.</summary>
    public ulong LocalShadows;

    /// <summary>x: directional cascade 2D-array bindless index; y: local shadow atlas 2D bindless index; z: unused; w: cascade count (0 or 4).</summary>
    public UInt4 ShadowMaps;

    /// <summary>x: inverse directional shadow map resolution; y: directional fade start distance; z: directional shadow max distance; w: inverse local atlas resolution.</summary>
    public Vector4 ShadowParams;

    /// <summary>xy: current frame sub-pixel NDC jitter; zw: unused.</summary>
    public Vector4 Jitter;

    /// <summary>x: denoised GTAO bindless texture index (0 when disabled); y: the mask of the texture feedback's pixel hash; z, w: unused.</summary>
    public UInt4 PostMaps;

    /// <summary>
    /// Ray-traced shadows (<c>forward.slang</c> with <c>WEFT_RT</c>): x: the cosine of the sun's angular radius (1 for a point-like sun); y: the rays per pixel and light; z: the bits of <see cref="RayShadowFlags"/>; w: unused.
    /// </summary>
    public Vector4 RayShadows;

    /// <summary>
    /// Ray-traced reflections (the same variant): x: 1 when the forward pass traces them, 0 when not; y: the roughness above which a surface keeps the prefiltered environment; z: the bits of <see cref="RayReflectionFlags"/>;
    /// w: unused.
    /// </summary>
    public Vector4 RayReflections;

    /// <summary>The device address of the frame's <see cref="GpuGiVolume"/> records (global illumination, <c>gi.slang</c>), in the order they are layered: the lowest priority first. 0 when no volume is active.</summary>
    public ulong GiVolumes;

    /// <summary>The number of active volumes (at most <see cref="GiMath.MaxVolumes"/>).</summary>
    public uint GiCount;

    /// <summary>The bits of <see cref="GiFrameFlags"/>.</summary>
    public uint GiFlagBits;
}

/// <summary>The bits of <see cref="GpuFrameData.GiFlagBits"/> (<c>GI_FRAME_*</c> in <c>gi.slang</c>).</summary>
public static class GiFrameFlags
{
    /// <summary>The probes' distance moments are not used to weigh the probes around a point (a test of what they do).</summary>
    public const uint NoVisibility = 1;
}

/// <summary>
/// One volume of light probes as the shaders read it (<c>GiVolumeRecord</c> in <c>common.slang</c>, 112 bytes). The positions are relative to the camera, like everything the frame draws. The first probe update of the
/// frame and the number of probes this frame updates are in <see cref="Update"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuGiVolume
{
    /// <summary>xyz: where probe (0, 0, 0) is, relative to the camera; w: the distance between two probes.</summary>
    public Vector4 Origin;

    /// <summary>xyz: the probes along each axis; w: how many probe tiles an atlas has in a row.</summary>
    public UInt4 Counts;

    /// <summary>x: the normal bias, in metres; y: the view bias, in metres; z: the hysteresis; w: the longest distance the distance atlas keeps, in metres.</summary>
    public Vector4 Params;

    /// <summary>The irradiance atlas: x: its bindless sampled index; y: its storage index; z, w: its size in texels.</summary>
    public UInt4 Irradiance;

    /// <summary>The distance atlas: x: its bindless sampled index; y: its storage index; z, w: its size in texels.</summary>
    public UInt4 Distance;

    /// <summary>x: the first probe this frame updates; y: how many it updates; z: rays per probe; w: the bits of <see cref="GiVolumeFlags"/>.</summary>
    public UInt4 Update;

    /// <summary>x: the bindless sampler the atlases are read with (linear, clamped); y, z, w: unused.</summary>
    public UInt4 Misc;
}

/// <summary>The bits of <see cref="GpuGiVolume.Update"/> <c>w</c> (<c>GI_VOLUME_*</c> in <c>gi.slang</c>).</summary>
public static class GiVolumeFlags
{
    /// <summary>The volume's probes have not all been updated since it was made or moved: an update keeps nothing of what the atlas held.</summary>
    public const uint FirstSweep = 1;
}

/// <summary>Push constants of the "GI trace" pass (<c>gi_trace.slang</c>), one dispatch for each volume.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuGiTracePush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>Device address of this volume's part of the ray buffer: a <c>float4</c> a ray (radiance, then the distance to the hit).</summary>
    public ulong Rays;

    /// <summary>The volume's index in the frame's records.</summary>
    public uint Volume;

    /// <summary>The number of the frame: it picks the rotation of the ray directions and the light picks.</summary>
    public uint FrameIndex;

    /// <summary>The bits of <see cref="GiTraceFlags"/>.</summary>
    public uint Flags;
    public uint Unused0;
}

/// <summary>The bits of <see cref="GpuGiTracePush.Flags"/> (<c>GI_TRACE_*</c> in <c>gi_trace.slang</c>).</summary>
public static class GiTraceFlags
{
    /// <summary>The sun casts a shadow on what a probe's ray hits.</summary>
    public const uint SunShadow = 1;

    /// <summary>The local lights that have a shadow cast it on what a probe's ray hits.</summary>
    public const uint LocalShadow = 2;
}

/// <summary>Push constants of the blend passes ("GI blend irradiance", "GI blend distance": <c>gi_blend.slang</c>) and the "GI borders" pass (<c>gi_borders.slang</c>, which uses the first two fields), one dispatch for each volume.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuGiBlendPush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>Device address of this volume's part of the ray buffer (see <see cref="GpuGiTracePush.Rays"/>).</summary>
    public ulong Rays;

    /// <summary>The volume's index in the frame's records.</summary>
    public uint Volume;

    /// <summary>The number of the frame (the trace's, so that the ray directions are found again).</summary>
    public uint FrameIndex;
    public uint Unused0;
    public uint Unused1;
}

/// <summary>The bits of <see cref="GpuFrameData.RayReflections"/> <c>z</c> (<c>RT_REFLECT_*</c> in <c>rt_reflections.slang</c>).</summary>
public static class RayReflectionFlags
{
    /// <summary>The sun casts a shadow on what a reflection shows (a shadow ray is traced toward it).</summary>
    public const uint Sun = 1;

    /// <summary>The local lights that have a shadow cast it on what a reflection shows.</summary>
    public const uint Local = 2;
}

/// <summary>The bits of <see cref="GpuFrameData.RayShadows"/> <c>z</c> (<c>RT_SHADOW_*</c> in <c>forward.slang</c>'s variant).</summary>
public static class RayShadowFlags
{
    /// <summary>The sun's shadow is traced by rays.</summary>
    public const uint Sun = 1;

    /// <summary>The shadow of every local light that casts one is traced by rays.</summary>
    public const uint Local = 2;
}

/// <summary>
/// Push constants of the depth and forward passes. Which instance a draw is for is its first instance (the vertex shader reads it as <c>SV_VulkanInstanceID</c>): an index in the frame's instance buffer,
/// whose record has the vertices, the materials and the rest. A direct draw passes it to <c>DrawIndexed</c>; the cull pass writes it into the commands of the indirect ones.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuDrawPush
{
    public ulong Frame;
}

/// <summary>A run of the cull pass's commands (<c>CullRange</c> in <c>cull.slang</c>): the instances of one bucket whose indices are in one block of the geometry pool.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCullRange
{
    /// <summary>The number of the run's first command (a command is <see cref="Weft.Graphics.DrawIndexedIndirectCommand.Size"/> bytes).</summary>
    public uint FirstCommand;

    /// <summary>How many instances were put in the run: the most commands it can hold.</summary>
    public uint Capacity;
}

/// <summary>What kind of volume a <see cref="GpuCullView"/> tests the instances' boxes against (<c>VIEW_*</c> in <c>cull.slang</c>).</summary>
internal enum CullViewKind : uint
{
    /// <summary>The main camera's view volume: five planes.</summary>
    Frustum = 0,

    /// <summary>A directional shadow cascade's orthographic box, in the light's space.</summary>
    Ortho = 1,

    /// <summary>A local light's sphere.</summary>
    Sphere = 2,
}

/// <summary>One view the cull pass tests the instances against (<c>CullView</c> in <c>cull.slang</c>), 96 bytes: a kind and what that kind needs in five vectors.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuCullView
{
    public CullViewKind Kind;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;

    /// <summary>By kind: the five planes of <see cref="CullViewKind.Frustum"/> (left, right, bottom, top, near); the three columns of the light's rotation, then (left, right, bottom, top) and (zMin, zMax) of <see cref="CullViewKind.Ortho"/>; the center and radius of <see cref="CullViewKind.Sphere"/>.</summary>
    public Vector4 Data0;
    public Vector4 Data1;
    public Vector4 Data2;
    public Vector4 Data3;
    public Vector4 Data4;
}

/// <summary>What the cull pass reads (<c>CullData</c> in <c>cull.slang</c>), 192 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCullData
{
    /// <summary>Pointer to the <see cref="GpuCullView"/>s.</summary>
    public ulong Views;

    /// <summary>Pointer to the <see cref="GpuCullRange"/>s, by <see cref="GpuInstance.Range"/>.</summary>
    public ulong Ranges;

    /// <summary>Pointer to the commands: view v's start at v * <see cref="TotalCommands"/>.</summary>
    public ulong Commands;

    /// <summary>Pointer to the counts of the commands written (zero when the pass starts): range r of view v is at v * <see cref="RangeCount"/> + r.</summary>
    public ulong Counters;

    public uint InstanceCount;
    public uint ViewCount;
    public uint RangeCount;

    /// <summary>The commands of all the ranges: what each view takes.</summary>
    public uint TotalCommands;

    /// <summary>0 keeps every instance in every view.</summary>
    public uint CullEnabled;

    /// <summary>1 for the first phase of the occlusion culling: the camera's view (0) also tests what survives its frustum against the depth pyramid and marks what that hides. 0 leaves occlusion out.</summary>
    public uint Occlusion;

    /// <summary>The second phase's view: where the commands of what it keeps go.</summary>
    public uint TargetView;

    /// <summary>The index in the counters of the number of instances the second phase found hidden.</summary>
    public uint OccludedCounter;

    /// <summary>Pointer to a uint for each instance: 1 for one that the first phase found hidden by the previous frame's pyramid, which the second phase tests again.</summary>
    public ulong Marks;

    /// <summary>The bindless index of the depth pyramid (all of its mip levels).</summary>
    public uint Pyramid;

    public uint PyramidMips;

    /// <summary>The size of the pyramid's first level.</summary>
    public uint PyramidWidth;
    public uint PyramidHeight;

    /// <summary>The size of the depth image the pyramid was made from.</summary>
    public uint DepthWidth;
    public uint DepthHeight;

    /// <summary>x: the camera's near distance; y: how much nearer than the pyramid's depth a box has to be before it is hidden (relative: <c>OcclusionMath.Epsilon</c>).</summary>
    public Vector4 Params;

    /// <summary>The unjittered view-projection that the pyramid was seen with: the previous frame's in the first phase, this frame's in the second.</summary>
    public Matrix4x4 ViewProj;

    /// <summary>xyz: what to add to a camera-relative position of this frame to be relative to the camera the pyramid was seen from (0 in the second phase).</summary>
    public Vector4 CameraDelta;
}

/// <summary>Push constants of the cull pass.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCullPush
{
    public ulong Frame;
    public ulong Data;
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuDebugPush
{
    public ulong Frame;

    /// <summary>The lines or triangles (see <c>debug_draw.slang</c>).</summary>
    public ulong Data;

    /// <summary>A line's width in pixels.</summary>
    public float Thickness;

    /// <summary>Multiplies the colors' alpha: less than one for the part of a line that is hidden.</summary>
    public float Alpha;
    public uint Unused0;
    public uint Unused1;
}

/// <summary>Push constants for the final tone-mapping and bloom composite pass (<c>tonemap.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTonemapPush
{
    public uint Texture;
    public uint Sampler;

    /// <summary>A <see cref="Tonemapper"/>.</summary>
    public uint Tonemapper;

    /// <summary>Upsampled bloom texture bindless index (0 when bloom is disabled).</summary>
    public uint BloomTexture;

    /// <summary>Linear clamp sampler bindless index used for bloom upsample.</summary>
    public uint BloomSampler;

    /// <summary>Linear multiplier applied to the bloom contribution before tone mapping.</summary>
    public float BloomIntensity;
    public uint Unused0;
    public uint Unused1;
}

/// <summary>Push constants of the ray-traced ambient occlusion (<c>rt_ao.slang</c>). The first fields are the ones <see cref="GpuGtaoPush"/> has by the same names, which the depth functions <c>gtao.slang</c> shares read.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuRtAoPush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>Device address of the frame's top-level acceleration structure.</summary>
    public ulong Tlas;

    /// <summary>Bindless sampled depth buffer index.</summary>
    public uint Depth;

    /// <summary>Bindless storage image index written by the pass.</summary>
    public uint Output;

    /// <summary>Target width in pixels.</summary>
    public uint Width;

    /// <summary>Target height in pixels.</summary>
    public uint Height;

    /// <summary>The frame's number: it varies the rays' noise.</summary>
    public uint FrameIndex;

    /// <summary>Rays per pixel (1 to 8).</summary>
    public uint Rays;

    /// <summary>The ray length, in metres: the occlusion radius.</summary>
    public float Radius;

    /// <summary>Contrast exponent applied to the resolved AO value.</summary>
    public float Strength;
}

/// <summary>Push constants for Ground-Truth Ambient Occlusion and its bilateral spatial denoise (<c>gtao.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuGtaoPush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>Bindless sampled depth buffer index.</summary>
    public uint Depth;

    /// <summary>Bindless sampled raw GTAO index (used by the denoise pass).</summary>
    public uint Input;

    /// <summary>Bindless storage image index written by the pass.</summary>
    public uint Output;

    /// <summary>Target width in pixels.</summary>
    public uint Width;

    /// <summary>Target height in pixels.</summary>
    public uint Height;

    /// <summary>Temporal noise phase index.</summary>
    public uint FrameIndex;

    /// <summary>World-space occlusion sampling radius in metres.</summary>
    public float Radius;

    /// <summary>Contrast exponent applied to the resolved AO value.</summary>
    public float Strength;
}

/// <summary>Push constants of the passes that build the depth pyramid (<c>hiz.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuHizPush
{
    /// <summary>Bindless sampled index of what is reduced: the depth image for the first level, else the level above.</summary>
    public uint Source;

    /// <summary>Bindless storage index of the level written.</summary>
    public uint Output;

    public uint SourceWidth;
    public uint SourceHeight;

    /// <summary>The size of the level written.</summary>
    public uint Width;
    public uint Height;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>Push constants for Temporal Anti-Aliasing (<c>taa.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTaaPush
{
    /// <summary>Row-major unjittered view-projection matrix of the previous frame.</summary>
    public Matrix4x4 PrevViewProj;

    /// <summary>xyz: offset from current camera-relative space to previous camera-relative space; w: history blend weight for the current frame.</summary>
    public Vector4 CameraDelta;

    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>Bindless sampled current-frame HDR texture index.</summary>
    public uint CurrentTexture;

    /// <summary>Bindless sampled previous-frame TAA history index.</summary>
    public uint HistoryTexture;

    /// <summary>Bindless sampled reverse-Z depth buffer index.</summary>
    public uint DepthTexture;

    /// <summary>Bindless storage index for the resolved TAA history write target.</summary>
    public uint OutputStorage;

    /// <summary>Optional bindless storage index for a transient HDR copy when <c>DebugDraw</c> runs after TAA (0 when unused).</summary>
    public uint DebugCopyStorage;

    /// <summary>Bindless linear clamp sampler index for history reconstruction.</summary>
    public uint LinearSampler;

    /// <summary>Target width in pixels.</summary>
    public uint Width;

    /// <summary>Target height in pixels.</summary>
    public uint Height;

    /// <summary>Non-zero when <see cref="HistoryTexture"/> contains valid prior-frame data.</summary>
    public uint HistoryValid;

    /// <summary>Reserved padding for 16-byte push constant size alignment.</summary>
    public uint Unused0;
}

/// <summary>Push constants for the bloom downsample and upsample compute passes (<c>bloom.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuBloomPush
{
    /// <summary>Bindless sampled source mip index.</summary>
    public uint SourceTexture;

    /// <summary>Bindless sampled downsample mip added during upsampling.</summary>
    public uint AdditiveTexture;

    /// <summary>Bindless storage index for the destination mip.</summary>
    public uint OutputStorage;

    /// <summary>Bindless linear clamp sampler index.</summary>
    public uint Sampler;

    /// <summary>Destination mip width in pixels.</summary>
    public uint Width;

    /// <summary>Destination mip height in pixels.</summary>
    public uint Height;

    /// <summary>Non-zero on the first downsample pass to apply the soft-knee threshold and Karis average.</summary>
    public uint IsFirstPass;

    /// <summary>Luminance threshold above which pixels contribute to bloom.</summary>
    public float Threshold;

    /// <summary>Soft-knee width around <see cref="Threshold"/> in [0, 1].</summary>
    public float SoftKnee;

    /// <summary>Tent filter radius in source texels during upsampling.</summary>
    public float FilterRadius;

    /// <summary>Source mip width in pixels.</summary>
    public uint SourceWidth;

    /// <summary>Source mip height in pixels.</summary>
    public uint SourceHeight;
}

/// <summary>The push constants of both auto-exposure passes (<c>exposure.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuExposurePush
{
    public ulong Frame;

    /// <summary>The 256 counters of the luminance histogram.</summary>
    public ulong Histogram;
    public uint Texture;

    /// <summary>The depth image: pixels with depth 0 (nothing drawn: the sky) are not measured.</summary>
    public uint Depth;
    public uint Width;
    public uint Height;

    /// <summary>1 to start the adaptation at the target (the first frame), 0 to move towards it.</summary>
    public uint Reset;
    public float MinLog2Luminance;
    public float Log2Range;
    public float LowPercentile;
    public float HighPercentile;
    public float MinEv100;
    public float MaxEv100;
    public float SpeedBright;
    public float SpeedDark;
    public float DeltaTime;

    /// <summary>1 to measure the pixels where nothing was drawn too: the sky of a <see cref="SkyEnvironment"/> is light, not a clear colour.</summary>
    public uint MeterSky;
    /// <summary>The stops the auto-exposure darkens a scene by per stop it is below <see cref="ExposureMath.DarkSceneKnee"/>.</summary>
    public float DarkSceneBias;
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuFramePush
{
    public ulong Frame;
}

/// <summary>The push constants of <c>dfg.slang</c>, which makes the DFG table.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuDfgPush
{
    /// <summary>The storage image (bindless storage index) the table is written to.</summary>
    public uint Output;

    /// <summary>The table's width and height.</summary>
    public uint Size;

    /// <summary>How many importance samples integrate a texel.</summary>
    public uint SampleCount;
    public uint Unused;
}

/// <summary>The push constants of the atmosphere's compute passes (<c>atmosphere.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuAtmospherePush
{
    public uint Output;
    public uint Sampler;
    public uint Transmittance;
    public uint MultiScattering;
    public uint SkyView;
    public uint Face;
    public uint Size;

    /// <summary>km.</summary>
    public float Altitude;
    public Vector4 SunDirection;
    public Vector4 GroundAlbedo;
}

/// <summary>The push constants of the image-based lighting's compute passes (<c>ibl.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuIblPush
{
    public ulong Irradiance;
    public uint Output;
    public uint Source;
    public uint Sampler;
    public uint Face;
    public uint Size;
    public uint SourceSize;
    public uint SampleCount;
    public float Roughness;
    public float Lod;
    public uint Unused;
}

/// <summary>The push constants of the sky's draw (<c>sky.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuSkyPush
{
    public ulong Frame;
    public uint Atmosphere;
    public uint Texture;
    public uint Sampler;
    public uint Transmittance;

    /// <summary>km.</summary>
    public float Altitude;
    public float MapSize;
    public Vector4 SunDirection;
}

/// <summary>Push constants for the GPU compute skinning pass (<c>skinning.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuSkinningPush
{
    public ulong SourceVertices;
    public ulong SkinVertices;
    public ulong JointMatrices;
    public ulong OutputVertices;
    public uint SourceOffset;
    public uint OutputOffset;
    public uint VertexCount;
    public uint JointCount;
}

/// <summary>Push constants of the pass that writes the top-level acceleration structure's instance records from the frame's instances (<c>tlas_instances.slang</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTlasPush
{
    /// <summary>The frame's <see cref="GpuInstance"/>s.</summary>
    public ulong Instances;

    /// <summary>Where the records go: <see cref="AccelerationStructure.InstanceBytes"/> each.</summary>
    public ulong Output;

    /// <summary>The number of instances.</summary>
    public uint Count;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}

/// <summary>A ray for the pass that traces a list of rays against the frame's top-level structure (<c>rt_trace.slang</c>): camera-relative, 32 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTraceRay
{
    public Vector3 Origin;

    /// <summary>The nearest distance, in units of <see cref="Direction"/>, a hit counts at.</summary>
    public float TMin;

    public Vector3 Direction;

    /// <summary>The farthest distance, in units of <see cref="Direction"/>.</summary>
    public float TMax;
}

/// <summary>What one ray found (<c>rt_trace.slang</c>), 32 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTraceResult
{
    /// <summary>The mesh instance that was hit (its index in the frame's instances), or <see cref="uint.MaxValue"/> when nothing was.</summary>
    public uint Instance;

    /// <summary>The triangle, counted from the first index of the instance's draw, or <see cref="uint.MaxValue"/>.</summary>
    public uint Primitive;

    /// <summary>The barycentric weights of the hit's second and third vertex.</summary>
    public float U;
    public float V;

    /// <summary>The distance to the hit, in units of the ray's direction (0 for a trace that only asks whether anything is hit).</summary>
    public float T;

    /// <summary>Bit 0: the ray hit something. Bit 1: it hit the front face (counter-clockwise seen from the origin).</summary>
    public uint Flags;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>Push constants of the ray tracing pass (<c>rt_trace.slang</c>): <see cref="GpuTraceRay"/>s in, <see cref="GpuTraceResult"/>s out.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTracePush
{
    public ulong Rays;
    public ulong Results;

    /// <summary>The top-level structure's <see cref="Weft.Graphics.AccelerationStructure.Address"/>.</summary>
    public ulong Tlas;
    public uint Count;

    /// <summary>0: the nearest hit; 1: only whether anything is hit.</summary>
    public uint Mode;

    /// <summary>The instance mask of the trace (<c>RT_MASK_*</c> in <c>rt.slang</c>): an instance is hit when its mask has one of these bits.</summary>
    public uint Mask;
    public uint Pad;
}

/// <summary>The bits of <see cref="GpuPathTracePush.Flags"/> (<c>PT_*</c> in <c>pathtrace.slang</c>).</summary>
public static class PathTraceFlags
{
    /// <summary>A sample is traced this frame (otherwise the sum is only written to the image).</summary>
    public const uint AddSample = 1;

    /// <summary>No direct light sampling: the sun is found by the BSDF's samples alone (a switch for tests).</summary>
    public const uint BsdfOnly = 2;

    /// <summary>The sun's shadow rays are traced.</summary>
    public const uint SunShadows = 4;

    /// <summary>The sky is the atmosphere's sky-view table.</summary>
    public const uint SkyAtmosphere = 8;

    /// <summary>The sky is an environment map (a cube); with neither this nor <see cref="SkyAtmosphere"/> the sky is the ambient colors.</summary>
    public const uint SkyMap = 16;

    /// <summary>The frame has no acceleration structure: every ray escapes.</summary>
    public const uint NoScene = 32;
}

/// <summary>Push constants of the path tracer (<c>pathtrace.slang</c>, 80 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuPathTracePush
{
    /// <summary>The device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>The device address of the accumulation buffer: a <c>float4</c> per pixel, the sum of the samples' radiance and their count.</summary>
    public ulong Accum;

    /// <summary>The HDR image's bindless storage index.</summary>
    public uint Output;
    public uint Width;
    public uint Height;

    /// <summary>The samples the sum already holds; 0 starts it again.</summary>
    public uint SampleIndex;
    public uint MaxBounces;

    /// <summary>The bits of <see cref="PathTraceFlags"/>.</summary>
    public uint Flags;

    /// <summary>The largest exposed luminance a sample may have, 0 for no limit.</summary>
    public float ClampLuminance;

    /// <summary>The sun's angular radius, in radians.</summary>
    public float SunRadius;

    /// <summary>The sky-view table (atmosphere) or the environment map's bindless index.</summary>
    public uint SkyTexture;
    public uint SkySampler;
    public uint SkyTransmittance;

    /// <summary>The camera's altitude above the ground, km (the atmosphere).</summary>
    public float SkyAltitude;

    /// <summary>xyz: toward the sun, for the atmosphere's table.</summary>
    public Vector4 SkySun;
}
