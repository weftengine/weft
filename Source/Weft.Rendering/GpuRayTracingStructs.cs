using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Weft.Rendering;

// The structs of ray tracing, the path tracer and global illumination that the shaders read (Shaders/common.slang and the passes' own files), as in GpuStructs.cs. Their sizes
// and field offsets are checked by tests.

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

    /// <summary>x: the bindless sampler the atlases are read with (linear, clamped); y, z: the device address of the volume's probe data (<c>float4</c> a probe: the relocation offset in metres, and the state), low and high word; w: unused.</summary>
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

/// <summary>
/// Push constants of the blend passes ("GI blend irradiance", "GI blend distance": <c>gi_blend.slang</c>), the "GI borders" pass (<c>gi_borders.slang</c>, which uses the first two fields) and the "GI relocate" pass
/// (<c>gi_relocate.slang</c>), one dispatch for each volume. The "GI probe states" pass of the last one has its counters where the others have the rays.
/// </summary>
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

/// <summary>Push constants of the probe visualisation ("GI probes gather" and "GI probes": <c>gi_probes.slang</c>), one dispatch and two draws for each volume.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuGiProbesPush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>The device address of the draws' arguments: five <c>uint</c>s for the active spheres, then (32 bytes on) five for the inactive ones.</summary>
    public ulong Arguments;

    /// <summary>The device address of the list of the active probes' indices.</summary>
    public ulong Active;

    /// <summary>The device address of the list of the inactive probes' indices.</summary>
    public ulong Inactive;

    /// <summary>The volume's index in the frame's records.</summary>
    public uint Volume;

    /// <summary>The indices of one sphere.</summary>
    public uint IndexCount;

    /// <summary>1 to list the inactive probes too.</summary>
    public uint ShowInactive;
    public uint Unused0;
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
