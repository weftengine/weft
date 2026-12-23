using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>Which global illumination the renderer makes (Docs/engine/graphics/gi.md).</summary>
public enum GiMode : byte
{
    /// <summary>None: the diffuse ambient light is the environment's, or the two-colour hemisphere.</summary>
    Off = 0,

    /// <summary>
    /// Dynamic diffuse global illumination: the <see cref="GiVolume"/>s of the scene keep a grid of light probes up to date with rays, and the surfaces inside a volume take their diffuse ambient light from them. It
    /// has an effect only when the scene has a volume and the device can trace rays (<see cref="GraphicsDevice.SupportsRayQuery"/>); otherwise it is ignored, with one log line.
    /// </summary>
    Ddgi = 1,
}

/// <summary>A <see cref="GiVolume"/> of a scene (<see cref="RenderScene.GiVolumes"/>): the volume and where its box is centred, relative to the scene's origin.</summary>
/// <param name="Position">The centre of the volume's box, relative to <see cref="RenderScene.Origin"/>.</param>
/// <param name="Volume">The volume.</param>
public readonly record struct GiVolumePlacement(Vector3 Position, GiVolume Volume);

/// <summary>A volume as a source of placements hands it to the renderer: <c>Key</c> is what tells it from the others from one frame to the next (the entity's id).</summary>
internal readonly record struct GiVolumeSource(ulong Key, Double3 Position, GiVolume Volume);

/// <summary>The probes of a volume: how many there are along each axis, and the spacing they ended up with.</summary>
/// <param name="Size">The size the volume was asked for, with the defaults filled in.</param>
/// <param name="Spacing">The distance between two probes, in metres: the one asked for, or a larger one when the limits were over.</param>
/// <param name="CountX">The probes along x.</param>
/// <param name="CountY">The probes along y.</param>
/// <param name="CountZ">The probes along z.</param>
/// <param name="Grown">Whether <paramref name="Spacing"/> is larger than the one asked for.</param>
internal readonly record struct GiGrid(Vector3 Size, float Spacing, int CountX, int CountY, int CountZ, bool Grown)
{
    /// <summary>The probes of the volume.</summary>
    public int Probes => CountX * CountY * CountZ;

    /// <summary>The distance between the first probe and the last along each axis (at least the volume's size: a whole number of spacings).</summary>
    public Vector3 Extent => new Vector3(CountX - 1, CountY - 1, CountZ - 1) * Spacing;
}

/// <summary>What global illumination did in the last frame that had volumes (all zero when it did not run).</summary>
/// <param name="Volumes">The volumes that were active.</param>
/// <param name="Probes">The probes of those volumes.</param>
/// <param name="ProbesTraced">The probes the frame updated (the budget, <see cref="RenderSettings.GiProbesPerFrame"/>, may leave some for the next frames).</param>
/// <param name="Rays">The rays the frame traced.</param>
/// <param name="AtlasBytes">The memory of the volumes' atlases.</param>
/// <param name="ProbesActive">How many of the probes were active (not classified inactive, see <see cref="GiMath.RecheckUpdates"/>) when a frame a few frames ago ended: the GPU's count, which is read back once that frame is done. -1 before the first one.</param>
/// <param name="ProbesInactive">How many of the probes were inactive then (they are not traced, and weigh nothing). -1 before the first count.</param>
/// <param name="ProbesRelocated">How many of the active probes were moved from their place in the grid then.</param>
public readonly record struct GiStats(int Volumes, int Probes, int ProbesTraced, int Rays, long AtlasBytes, int ProbesActive = -1, int ProbesInactive = -1, int ProbesRelocated = -1);

/// <summary>The numbers and layouts of the light probe volumes, which the shaders (<c>gi.slang</c>) share.</summary>
internal static class GiMath
{
    /// <summary>The volumes that are active at a time: the ones nearest the camera.</summary>
    public const int MaxVolumes = 4;

    /// <summary>The most probes along an axis, and in a volume.</summary>
    public const int MaxProbesPerAxis = 64;

    public const int MaxProbes = 32768;

    /// <summary>The fewest and the most rays a probe traces (the shader keeps them in a group's memory, which is 256 entries).</summary>
    public const int MinRays = 32;

    public const int MaxRays = 256;

    /// <summary>The most probes a frame updates, whatever <see cref="RenderSettings.GiProbesPerFrame"/> says: the rays of a frame are one buffer, and a dispatch has a limit of groups.</summary>
    public const int MaxProbesPerFrame = 8192;

    /// <summary>The texels of a probe's tile in the irradiance atlas (8 by 8, and a border of one texel) and in the distance atlas (16 by 16, and a border).</summary>
    public const int IrradianceInterior = 8;

    public const int DistanceInterior = 16;

    public const int IrradianceTile = IrradianceInterior + 2;

    public const int DistanceTile = DistanceInterior + 2;

    /// <summary>The exponent the irradiance is stored with (its value to the power of 1 over this): it spends the half float's precision where the eye looks.</summary>
    public const float IrradianceGamma = 5f;

    /// <summary>
    /// How far, in the stored (encoded) irradiance, a probe's new value may be from its old one, as a share of the old one's largest channel (or of 1 when that is smaller), before the change counts as large (see
    /// <see cref="IsLargeChange"/>). <see cref="ChangeFrames"/> large changes in a row, the same way, drop the old value (a light switched on).
    /// </summary>
    public const float ChangeThreshold = 0.25f;

    /// <summary>
    /// How many frames in a row a texel's change must be large, and the same way (brighter or darker), before the blend drops the old value (see <see cref="Streak"/>). The rays of a probe that sees a little of a sunlit
    /// floor are noisy enough to make a large change now and then, and even two in a row, but noise goes one way and then the other, and a light that was switched on keeps going the same way.
    /// </summary>
    public const int ChangeFrames = 3;

    /// <summary>
    /// Whether a texel of the irradiance atlas changes by a large amount from <paramref name="previous"/> to <paramref name="next"/> (both stored values: the irradiance to the power of 1 / <see cref="IrradianceGamma"/>): a channel
    /// moves by more than <see cref="ChangeThreshold"/> times the largest channel of <paramref name="previous"/>, or than <see cref="ChangeThreshold"/> when that is below 1. The test is relative, so a bright scene is not held to a
    /// stricter one than a dim one: about three times the light, or a quarter of it. The blend (gi_blend.slang) drops the old value when this is true <see cref="ChangeFrames"/> frames in a row (see <see cref="Streak"/>).
    /// </summary>
    public static bool IsLargeChange(Vector3 previous, Vector3 next)
    {
        Vector3 change = Vector3.Abs(next - previous);
        float largest = MathF.Max(previous.X, MathF.Max(previous.Y, previous.Z));
        return MathF.Max(change.X, MathF.Max(change.Y, change.Z)) > ChangeThreshold * MathF.Max(largest, 1f);
    }

    /// <summary>
    /// One frame of the blend's count of large changes, as gi_blend.slang keeps it in a texel's alpha: <paramref name="streak"/> is what the texel held (positive for changes to brighter, negative for darker), and the result is
    /// what it holds after the change from <paramref name="previous"/> to <paramref name="next"/>, with <paramref name="drop"/> true when the old value is dropped this frame (the count then starts again from 0). A change that
    /// is not large, or goes the other way, starts the count again.
    /// </summary>
    public static int Streak(int streak, Vector3 previous, Vector3 next, out bool drop)
    {
        drop = false;
        if (!IsLargeChange(previous, next))
            return 0;

        Vector3 delta = next - previous;
        int direction = delta.X + delta.Y + delta.Z >= 0f ? 1 : -1;
        int count = streak * direction > 0 ? streak + direction : direction;
        if (Math.Abs(count) < ChangeFrames)
            return count;

        drop = true;
        return 0;
    }

    /// <summary>The distance the distance atlas keeps, as a multiple of the spacing.</summary>
    public const float MaxDistanceSpacings = 1.5f;

    /// <summary>How far a probe may be moved from its place in the grid by relocation, along each axis, as a fraction of the spacing (the paper's 0.45: a probe never leaves its cell's half).</summary>
    public const float MaxOffsetSpacings = 0.45f;

    /// <summary>The distance a probe keeps from the surface it sees nearest, as a fraction of the spacing: a probe nearer than this is moved away from it, and one that left a wall is put this far past it.</summary>
    public const float MinFrontSpacings = 0.1f;

    /// <summary>The share of a probe's rays that hit the back of a surface (it is inside geometry) above which the probe is relocated or, if it cannot get out, made inactive.</summary>
    public const float BackfaceFraction = 0.25f;

    /// <summary>A probe that sees no surface within this many spacings is inactive: no point a surface can be at is shaded with it (its cell's far corner is 1.73 spacings away).</summary>
    public const float FarSpacings = 2f;

    /// <summary>An inactive probe is looked at again once in this many of its updates, with <see cref="RecheckRays"/> of its rays, to find it active when what hid it has gone.</summary>
    public const int RecheckUpdates = 16;

    /// <summary>The rays an inactive probe traces when it is looked at again (every <c>rays / RecheckRays</c>-th of its set, at least one).</summary>
    public const int RecheckRays = 32;

    /// <summary>What a field a scene file left out (0) is.</summary>
    public static readonly Vector3 DefaultSize = new(10f, 5f, 10f);

    public const float DefaultSpacing = 1.5f;

    public const int DefaultRays = 128;

    public const float DefaultHysteresis = 0.97f;

    public const float DefaultBias = 0.25f;

    /// <summary>A probe's record in a volume's probe data: where relocation moved it from its place in the grid (xyz, metres) and its state (w: under 1 active, 1 or more inactive), four floats.</summary>
    public const int ProbeRecordBytes = 16;

    private const float MinSpacing = 0.05f;

    private const float MaxSpacing = 100f;

    private const float MaxSize = 100000f;

    /// <summary>The size of a volume's box, a side of 0 (or nonsense) being the default's.</summary>
    public static Vector3 Size(in GiVolume volume) => new(
        Side(volume.Size.X, DefaultSize.X),
        Side(volume.Size.Y, DefaultSize.Y),
        Side(volume.Size.Z, DefaultSize.Z));

    private static float Side(float value, float fallback) => float.IsFinite(value) && value > 0f ? MathF.Min(value, MaxSize) : fallback;

    /// <summary>The spacing asked for: 0 (or nonsense) is the default.</summary>
    public static float Spacing(in GiVolume volume) => float.IsFinite(volume.ProbeSpacing) && volume.ProbeSpacing > 0f ? Math.Clamp(volume.ProbeSpacing, MinSpacing, MaxSpacing) : DefaultSpacing;

    /// <summary>The rays of a probe, 32 to 256 (0 is the default).</summary>
    public static int Rays(in GiVolume volume) => volume.RaysPerProbe <= 0 ? DefaultRays : Math.Clamp(volume.RaysPerProbe, MinRays, MaxRays);

    /// <summary>The share of a probe's old value that is kept (0 is the default).</summary>
    public static float Hysteresis(in GiVolume volume) => float.IsFinite(volume.Hysteresis) && volume.Hysteresis > 0f ? Math.Clamp(volume.Hysteresis, 0f, 0.999f) : DefaultHysteresis;

    /// <summary>A bias as a fraction of the spacing (0 is the default).</summary>
    public static float Bias(float value) => float.IsFinite(value) && value > 0f ? Math.Min(value, 2f) : DefaultBias;

    /// <summary>
    /// The probes of a volume of this size and spacing: <c>ceil(size / spacing) + 1</c> along each axis (at least two, so that a cell has probes around it), at most 64 along one and 32768 in all. A volume over the limits gets a larger spacing
    /// (a few percent at a time, until it fits).
    /// </summary>
    public static GiGrid Resolve(Vector3 size, float spacing)
    {
        float asked = spacing;
        int x = Count(size.X, spacing);
        int y = Count(size.Y, spacing);
        int z = Count(size.Z, spacing);
        while (x > MaxProbesPerAxis || y > MaxProbesPerAxis || z > MaxProbesPerAxis || (long)x * y * z > MaxProbes)
        {
            spacing *= 1.02f;
            x = Count(size.X, spacing);
            y = Count(size.Y, spacing);
            z = Count(size.Z, spacing);
        }

        return new GiGrid(size, spacing, x, y, z, spacing > asked);
    }

    /// <summary>The probes of a <see cref="GiVolume"/>, with its defaults filled in.</summary>
    public static GiGrid Resolve(in GiVolume volume) => Resolve(Size(volume), Spacing(volume));

    private static int Count(float size, float spacing) => Math.Max((int)MathF.Ceiling((size / spacing) - 1e-4f), 1) + 1;

    /// <summary>
    /// The atlas of <paramref name="probes"/> tiles of <paramref name="interior"/> texels (and a border): the tiles are laid out in rows of <c>ceil(sqrt(probes))</c>, so that no side is longer than a device's limit even for
    /// the 32768 probes of the largest volume (a row of 64 by 64 probes would be 40960 texels wide).
    /// </summary>
    public static (uint TilesAcross, uint Width, uint Height) Atlas(int probes, int interior)
    {
        uint across = (uint)Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(probes)));
        uint rows = ((uint)probes + across - 1) / across;
        uint tile = (uint)interior + 2;
        return (across, across * tile, rows * tile);
    }

    /// <summary>The memory of a volume's two atlases (RGBA16F and RG16F).</summary>
    public static long AtlasBytes(int probes)
    {
        (_, uint iw, uint ih) = Atlas(probes, IrradianceInterior);
        (_, uint dw, uint dh) = Atlas(probes, DistanceInterior);
        return ((long)iw * ih * 8) + ((long)dw * dh * 4);
    }

    /// <summary>The distance from a point to a box (0 inside it).</summary>
    public static double DistanceToBox(Double3 point, Double3 center, Vector3 half)
    {
        double dx = Math.Max(Math.Abs(point.X - center.X) - half.X, 0.0);
        double dy = Math.Max(Math.Abs(point.Y - center.Y) - half.Y, 0.0);
        double dz = Math.Max(Math.Abs(point.Z - center.Z) - half.Z, 0.0);
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    /// <summary>
    /// Picks the volumes that are active: at most <see cref="MaxVolumes"/> of the enabled ones, the nearest to <paramref name="camera"/> (the distance to the box; the higher priority, then the one found first, when two are equally
    /// near). The indices into <paramref name="sources"/> are returned in the order they are layered in: the lowest priority first, so that a higher one is blended over a lower one.
    /// </summary>
    public static void SelectActive(IReadOnlyList<GiVolumeSource> sources, Double3 camera, List<int> result)
    {
        result.Clear();
        for (int i = 0; i < sources.Count; i++)
        {
            if (!sources[i].Volume.Disabled)
            {
                result.Add(i);
            }
        }

        if (result.Count > MaxVolumes)
        {
            var distances = new Dictionary<int, double>(result.Count);
            foreach (int i in result)
            {
                distances[i] = DistanceToBox(camera, sources[i].Position, Size(sources[i].Volume) * 0.5f);
            }

            result.Sort((a, b) =>
            {
                int byDistance = distances[a].CompareTo(distances[b]);
                if (byDistance != 0)
                {
                    return byDistance;
                }

                int byPriority = sources[b].Volume.Priority.CompareTo(sources[a].Volume.Priority);
                return byPriority != 0 ? byPriority : a.CompareTo(b);
            });
            result.RemoveRange(MaxVolumes, result.Count - MaxVolumes);
        }

        result.Sort((a, b) =>
        {
            int byPriority = sources[a].Volume.Priority.CompareTo(sources[b].Volume.Priority);
            return byPriority != 0 ? byPriority : a.CompareTo(b);
        });
    }

    /// <summary>
    /// Shares a frame's probe budget among the volumes and moves their cursors. A volume that fits in the budget with the others is updated whole every frame; otherwise each is updated in chunks of
    /// <c>ceil(probes / ceil(total / budget))</c> probes, in order, so that every probe is updated once in <c>ceil(total / budget)</c> frames (a volume's last chunk of its sweep is the shorter one). <paramref name="first"/> and <paramref name="count"/>
    /// are what each volume updates this frame, and <paramref name="swept"/> says whether the frame ends a sweep (the next one begins at the first probe again).
    /// </summary>
    /// <param name="probes">The probes of each volume.</param>
    /// <param name="budget">The probes a frame may update.</param>
    /// <param name="cursors">Where each volume's sweep is (the first probe it updates next); moved by the call.</param>
    /// <param name="first">The first probe each volume updates.</param>
    /// <param name="count">How many probes each volume updates.</param>
    /// <param name="swept">Whether each volume's sweep ends with this frame.</param>
    public static void PlanUpdates(ReadOnlySpan<int> probes, int budget, Span<int> cursors, Span<int> first, Span<int> count, Span<bool> swept)
    {
        long total = 0;
        foreach (int p in probes)
        {
            total += p;
        }

        budget = Math.Clamp(budget, 1, MaxProbesPerFrame);
        long period = Math.Max((total + budget - 1) / budget, 1);
        for (int i = 0; i < probes.Length; i++)
        {
            int chunk = (int)((probes[i] + period - 1) / period);
            int start = cursors[i] >= 0 && cursors[i] < probes[i] ? cursors[i] : 0;
            int amount = Math.Min(chunk, probes[i] - start);
            first[i] = start;
            count[i] = amount;
            int next = start + amount;
            swept[i] = next >= probes[i];
            cursors[i] = swept[i] ? 0 : next;
        }
    }
}

/// <summary>
/// What the renderer keeps of one <see cref="GiVolume"/> between frames: its two atlases (the irradiance, RGBA16F, and the distance moments, RG16F, with a tile for each probe), where its sweep of the probes is, and
/// where it is. Freed with <see cref="Frame.Defer"/> when the volume goes, changes its probes or is not one of the nearest any more.
/// </summary>
internal sealed class GiVolumeState : IDisposable
{
    private readonly GraphicsDevice _device;

    public GiVolumeState(GraphicsDevice device, ulong key, GiGrid grid, Double3 center)
    {
        _device = device;
        Key = key;
        Grid = grid;
        Center = center;
        (TilesAcross, uint iw, uint ih) = GiMath.Atlas(grid.Probes, GiMath.IrradianceInterior);
        (_, uint dw, uint dh) = GiMath.Atlas(grid.Probes, GiMath.DistanceInterior);
        const ImageUsage Usage = ImageUsage.Sampled | ImageUsage.Storage | ImageUsage.TransferDestination | ImageUsage.TransferSource;
        string name = $"GI volume {key}";
        Irradiance = device.CreateImage(new ImageDescription(PixelFormat.R16G16B16A16Sfloat, iw, ih, Usage), name + " irradiance");
        Distance = device.CreateImage(new ImageDescription(PixelFormat.R16G16Sfloat, dw, dh, Usage), name + " distance");
        IrradianceSampled = device.Bindless.AddSampledImage(Irradiance);
        IrradianceStorage = device.Bindless.AddStorageImage(Irradiance.View);
        DistanceSampled = device.Bindless.AddSampledImage(Distance);
        DistanceStorage = device.Bindless.AddStorageImage(Distance.View);
        ProbeData = device.CreateBuffer((ulong)grid.Probes * GiMath.ProbeRecordBytes, BufferUsage.Storage | BufferUsage.TransferDestination | BufferUsage.TransferSource, MemoryKind.DeviceLocal, name + " probes");
    }

    public ulong Key { get; }

    public GiGrid Grid { get; }

    /// <summary>Where the centre of the volume's box was when the probes last began a sweep: a volume that moved starts again.</summary>
    public Double3 Center { get; set; }

    public uint TilesAcross { get; }

    public GpuImage Irradiance { get; }

    public GpuImage Distance { get; }

    public uint IrradianceSampled { get; }

    public uint IrradianceStorage { get; }

    public uint DistanceSampled { get; }

    public uint DistanceStorage { get; }

    /// <summary>The state both atlases are in between frames.</summary>
    public ImageState State { get; set; } = ImageState.Undefined;

    /// <summary>The first probe the next frame updates (the budget's round-robin).</summary>
    public int Cursor { get; set; }

    /// <summary>Whether every probe has been updated since the volume was made or moved: until then an update keeps nothing of the old value.</summary>
    public bool Swept { get; set; }

    public long Bytes => GiMath.AtlasBytes(Grid.Probes);

    /// <summary>The bytes of the probe data: a <c>float4</c> a probe (the offset relocation gave it, and its state).</summary>
    public long ProbeDataBytes => (long)Grid.Probes * GiMath.ProbeRecordBytes;

    /// <summary>The probes' offsets and states, <c>float4</c> each: xyz the offset from the grid in metres, w the state (<c>GI_PROBE_*</c> in <c>gi.slang</c>). Zeroed when the volume is made or moved.</summary>
    public GpuBuffer ProbeData { get; }

    /// <summary>The state <see cref="ProbeData"/> is in between frames.</summary>
    public BufferState ProbeDataState { get; set; } = BufferState.Undefined;

    /// <summary>Whether the probe data must be zeroed this frame (the volume was made, or moved): every probe is active, at its place in the grid.</summary>
    public bool ProbeDataReset { get; set; } = true;

    /// <summary>
    /// The probe visualisation's buffers (made the first time it is drawn): the arguments of its indirect draws (the active spheres' at 0, the inactive ones' at 32 bytes; the instance count of each is what the gather pass added up), and
    /// the lists of the probes to draw. Null until then.
    /// </summary>
    public GpuBuffer? VisArguments { get; private set; }

    public GpuBuffer? VisActive { get; private set; }

    public GpuBuffer? VisInactive { get; private set; }

    public BufferState VisArgumentsState { get; set; } = BufferState.Undefined;

    public BufferState VisListsState { get; set; } = BufferState.Undefined;

    /// <summary>Makes the probe visualisation's buffers when they are not there.</summary>
    public void EnsureVisualisation()
    {
        if (VisArguments is not null)
        {
            return;
        }

        ulong list = (ulong)Grid.Probes * sizeof(uint);
        VisArguments = _device.CreateBuffer(64, BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.TransferDestination | BufferUsage.TransferSource, MemoryKind.DeviceLocal, $"GI volume {Key} probe draws");
        VisActive = _device.CreateBuffer(list, BufferUsage.Storage, MemoryKind.DeviceLocal, $"GI volume {Key} active probes");
        VisInactive = _device.CreateBuffer(list, BufferUsage.Storage, MemoryKind.DeviceLocal, $"GI volume {Key} inactive probes");
    }

    /// <summary>The volume starts again: its probes are updated from nothing, one sweep, and its relocation begins again.</summary>
    public void Restart()
    {
        Cursor = 0;
        Swept = false;
        ProbeDataReset = true;
    }

    public void Dispose()
    {
        _device.Bindless.RemoveStorageImage(DistanceStorage);
        _device.Bindless.RemoveSampledImage(DistanceSampled);
        _device.Bindless.RemoveStorageImage(IrradianceStorage);
        _device.Bindless.RemoveSampledImage(IrradianceSampled);
        Distance.Dispose();
        Irradiance.Dispose();
        ProbeData.Dispose();
        VisArguments?.Dispose();
        VisActive?.Dispose();
        VisInactive?.Dispose();
    }
}
