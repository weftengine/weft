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

    /// <summary>The mesh is drawn by its clusters (Docs/engine/graphics/cluster-lod.md): the cull pass lists the clusters its chunks choose (<see cref="GpuClusterChunk"/>), not the instance.</summary>
    public const uint Clustered = 16;

    /// <summary>A terrain that casts no shadows: it is in the acceleration structure for the rays that see it, and the rays of the shadows pass it by.</summary>
    public const uint NoShadow = 32;

    /// <summary>The joints mirror the mesh: the triangles of its skinned vertices are the other way round, which a ray has to be told (a mirroring <see cref="GpuInstance.World"/> it sees by itself).</summary>
    public const uint MirroredSkin = 64;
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

    /// <summary>The fog (<see cref="FogMath.Pack"/>): x: its density per metre where it is thickest, 0 for none; y: how fast it thins out above its height, per metre; z: the camera's height above that height; w: where it begins.</summary>
    public Vector4 Fog0;

    /// <summary>xyz: the fog's colour; w: the most it hides, 0 to 1.</summary>
    public Vector4 Fog1;

    /// <summary>x: the fog's phase (0 even, nearer 1 forward); y: how many times the Earth's air the haze is, 0 for none; z: the camera's height above sea level, in metres; w: 1 when there is fog or haze, else 0.</summary>
    public Vector4 Fog2;
}

/// <summary>
/// Push constants of the depth and forward passes. Which instance a draw is for is its first instance (the vertex shader reads it as <c>SV_VulkanInstanceID</c>): an index in the frame's instance buffer,
/// whose record has the vertices, the materials and the rest. A direct draw passes it to <c>DrawIndexed</c>; the cull pass writes it into the commands of the indirect ones.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuDrawPush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>
    /// Device address of the first command of an indirect draw (0 for a direct one). The debug view of the clusters (<see cref="DebugView.Clusters"/>) reads the first index of a draw's command from it: a cluster's
    /// first index is the same every frame, while the draw's number in the indirect draw is the place the cull pass gave its command, which changes from frame to frame.
    /// </summary>
    public ulong Commands;
}

/// <summary>A run of the cull pass's commands (<c>CullRange</c> in <c>cull.slang</c>): the instances of one bucket whose indices are in one block of the geometry pool.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCullRange
{
    /// <summary>The number of the run's first command (a command is <see cref="Weft.Graphics.DrawIndexedIndirectCommand.Size"/> bytes).</summary>
    public uint FirstCommand;

    /// <summary>How many commands its instances can make: one each, or for an instance drawn by clusters, as many as its mesh's level 0 has (no cut has more).</summary>
    public uint Capacity;
}

/// <summary>
/// A cluster of a mesh's levels of detail on the GPU (<c>LodCluster</c> in <c>cull.slang</c>, from <see cref="Weft.Content.ClusterData"/>), 48 bytes: the spheres its error and its parent's are measured from, in the
/// mesh's space, and its triangles in the mesh's indices (counted from the mesh's first one: its own, then its levels').
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuLodCluster
{
    /// <summary>xyz: the centre of its sphere; w: the radius.</summary>
    public Vector4 Bounds;

    /// <summary>The sphere of the group that replaces it.</summary>
    public Vector4 ParentBounds;

    public uint FirstIndex;

    /// <summary>How many indices it has (bits 0 to 23) and its level of detail (bits 24 to 31), which the debug views show: see <see cref="Pack"/>.</summary>
    public uint IndexCountLevel;

    /// <summary>Its error, in the mesh's units (0 at level 0).</summary>
    public float Error;

    /// <summary>Its parent's error: <see cref="float.PositiveInfinity"/> where nothing replaces it.</summary>
    public float ParentError;

    /// <summary>The value of <see cref="IndexCountLevel"/>.</summary>
    public static uint Pack(uint indexCount, int level) => indexCount | ((uint)level << 24);
}

/// <summary>Up to 64 clusters of one instance drawn by clusters, which one workgroup of the cull pass tests (<c>ClusterChunk</c> in <c>cull.slang</c>), 16 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuClusterChunk
{
    /// <summary>The address of its first cluster (<see cref="GpuLodCluster"/>).</summary>
    public ulong Clusters;

    /// <summary>The instance whose clusters they are.</summary>
    public uint Instance;

    /// <summary>How many clusters it has: 1 to 64.</summary>
    public uint Count;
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

/// <summary>What the cull pass reads (<c>CullData</c> in <c>cull.slang</c>), 224 bytes.</summary>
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

    /// <summary>Pointer to the <see cref="GpuClusterChunk"/>s: the workgroups after the instances' (<see cref="InstanceGroups"/>) test one each.</summary>
    public ulong Chunks;

    /// <summary>The workgroups of 64 that test the instances; the rest test clusters.</summary>
    public uint InstanceGroups;

    /// <summary>The index in the counters of the triangles the camera's views drew by clusters.</summary>
    public uint LodTriangleCounter;

    /// <summary>The choice of the clusters (<see cref="ClusterLodMath"/>): x the pixels a unit of error at a distance of 1 covers, y the nearest distance an error is seen from, z unused, w the threshold in pixels.</summary>
    public Vector4 Lod;

    /// <summary>xyz: the place the clusters are chosen from, relative to the camera: zero, or where the culling was frozen (<see cref="RenderSettings.FreezeCulling"/>).</summary>
    public Vector4 Eye;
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

    /// <summary>The colour of the boxes around the meshes (<c>boundsVs</c>), which has no <see cref="Data"/>.</summary>
    public uint Color;
    public uint Unused1;
}

/// <summary>The bits of <see cref="GpuTonemapPush.GradeFlags"/> (<c>GRADE_*</c> in <c>tonemap.slang</c>).</summary>
public static class GpuTonemapGradingFlags
{
    /// <summary>Apply the 3x3 white-balance matrix.</summary>
    public const uint WhiteBalance = 1;

    /// <summary>Apply mid-grey power contrast.</summary>
    public const uint Contrast = 2;

    /// <summary>Apply lift and gain.</summary>
    public const uint LiftGain = 4;

    /// <summary>Apply per-channel gamma.</summary>
    public const uint Gamma = 8;

    /// <summary>Apply Rec.709 luminance saturation.</summary>
    public const uint Saturation = 16;

    /// <summary>Apply elliptical corner vignette.</summary>
    public const uint Vignette = 32;

    /// <summary>Apply the 3D colour lookup table after tone mapping and sRGB encoding.</summary>
    public const uint Lut = 64;

    /// <summary>Apply per-frame film grain after tone mapping and sRGB encoding.</summary>
    public const uint Grain = 128;

    /// <summary>All stages applied to the linear HDR colour before tone mapping.</summary>
    public const uint LinearMask = WhiteBalance | Contrast | LiftGain | Gamma | Saturation | Vignette;

    /// <summary>All stages applied to the sRGB-encoded colour after tone mapping.</summary>
    public const uint DisplayMask = Lut | Grain;
}

/// <summary>Per-frame colour grading parameters read by <c>tonemap.slang</c> (<c>TonemapGrading</c>), 112 bytes (seven 16-byte rows).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTonemapGrading
{
    /// <summary>xyz: row 0 of the linear Rec.709 white-balance matrix; w: contrast exponent (<c>max(1 + Contrast, 0.01)</c>).</summary>
    public Vector4 WhiteBalance0;

    /// <summary>xyz: row 1 of the linear Rec.709 white-balance matrix; w: saturation factor (<c>1 + Saturation</c>).</summary>
    public Vector4 WhiteBalance1;

    /// <summary>xyz: row 2 of the linear Rec.709 white-balance matrix; w: vignette strength in [0, 1].</summary>
    public Vector4 WhiteBalance2;

    /// <summary>xyz: per-channel lift in [-1, 1]; w: vignette softness in [0.01, 1].</summary>
    public Vector4 Lift;

    /// <summary>xyz: per-channel gain factor (<c>1 + Gain</c>); w: LUT fade in [0, 1] (0 is full LUT, 1 leaves the picture as it was).</summary>
    public Vector4 Gain;

    /// <summary>xyz: inverse gamma exponent (<c>1 / max(1 + Gamma, 0.1)</c>); w: film grain strength in [0, 1].</summary>
    public Vector4 InvGamma;

    /// <summary>x: bindless LUT texture index; y: linear clamp sampler index; z: LUT size (16 or 32); w: frame index for film grain.</summary>
    public UInt4 Lut;
}

/// <summary>Push constants for the final tone-mapping, bloom composite and colour-grading pass (<c>tonemap.slang</c>), 40 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTonemapPush
{
    public uint Texture;
    public uint Sampler;

    /// <summary>A <see cref="Tonemapper"/>, or 2 to show the image as it is (a view of data: <see cref="DebugViews.IsData"/>).</summary>
    public uint Tonemapper;

    /// <summary>Upsampled bloom texture bindless index (0 when bloom is disabled).</summary>
    public uint BloomTexture;

    /// <summary>Linear clamp sampler bindless index used for bloom upsample.</summary>
    public uint BloomSampler;

    /// <summary>Linear multiplier applied to the bloom contribution before tone mapping.</summary>
    public float BloomIntensity;

    /// <summary>Active grading stage bits (<see cref="GpuTonemapGradingFlags"/>); 0 skips all grading and does not read <see cref="Grading"/>.</summary>
    public uint GradeFlags;

    /// <summary>Padding so <see cref="Grading"/> is 8-byte aligned.</summary>
    public uint Pad0;

    /// <summary>Device address of this frame's <see cref="GpuTonemapGrading"/> record (only read when <see cref="GradeFlags"/> is non-zero).</summary>
    public ulong Grading;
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
