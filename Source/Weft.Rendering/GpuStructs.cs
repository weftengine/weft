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

[StructLayout(LayoutKind.Sequential)]
public struct GpuInstance
{
    public Matrix4x4 World;

    /// <summary>transpose(inverse(World)): the matrix that carries normals along, for row vectors.</summary>
    public Matrix4x4 NormalMatrix;
    public uint VertexOffset;
    public uint Material;
    public uint Pad0;
    public uint Pad1;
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

    /// <summary>x: 1 / (cos inner - cos outer); y: -cos outer * x.</summary>
    public Vector4 Spot;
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
    public UInt4 Counts;
    public Vector4 SunDirection;
    public Vector4 SunColor;
    public Vector4 AmbientSky;
    public Vector4 AmbientGround;
    public Vector4 ProjScale;
    public ulong Instances;
    public ulong Reserved2;   // the vertices and materials are per model, in GpuDrawPush
    public ulong Reserved3;
    public ulong Lights;
    public ulong ClusterBounds;
    public ulong ClusterLights;
    public ulong Reserved0;
    public ulong Reserved1;

    /// <summary>x: the exposure the CPU chose (the factor the scene's luminance is multiplied by); y: the compensation; z: 1 to use the auto-exposure's, in <see cref="ExposureState"/>, instead.</summary>
    public Vector4 Exposure;

    /// <summary>The persistent buffer <c>exposure.slang</c> writes: x the exposure (without compensation), y the adapted EV100, z the scene's average luminance.</summary>
    public ulong ExposureState;

    /// <summary>The bindless index of the DFG table the BSDF's energy compensation reads (<c>dfg.slang</c>).</summary>
    public uint DfgTexture;

    /// <summary>The bindless index of the sampler it is read with.</summary>
    public uint DfgSampler;
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuDrawPush
{
    public ulong Frame;

    /// <summary>The vertices and materials of the model the draw belongs to: a draw's instance names its mesh's first vertex and its material in these.</summary>
    public ulong Vertices;
    public ulong Materials;

    /// <summary>The index of the instance in the frame's instance buffer.</summary>
    public uint Instance;
    public uint Unused;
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

[StructLayout(LayoutKind.Sequential)]
public struct GpuTonemapPush
{
    public uint Texture;
    public uint Sampler;

    /// <summary>A <see cref="Tonemapper"/>.</summary>
    public uint Tonemapper;
    public uint Unused;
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
    public float Unused0;
    public float Unused1;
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
