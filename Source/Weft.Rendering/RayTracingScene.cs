using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>What ray tracing's acceleration structures did in the last frame that built them (<see cref="SceneRenderer.RayTracingStats"/>).</summary>
/// <param name="BlasBuilt">Bottom-level structures recorded this frame: the meshes that were drawn for the first time with ray tracing on.</param>
/// <param name="BlasTriangles">The triangles they hold.</param>
/// <param name="BlasDeferred">Mesh instances that have no structure yet because this frame's build budget was spent: they are not in the top-level structure until a frame has room (usually the next one).</param>
/// <param name="TlasInstances">The instances the top-level structure was built over: every mesh instance of the frame. Those without a bottom-level structure (deferred, skinned or empty) are inactive.</param>
/// <param name="TlasActive">The instances that have a bottom-level structure, which is what a ray can hit.</param>
/// <param name="StructureBytes">The memory of every acceleration structure the device has (<see cref="GraphicsDevice.AccelerationStructureBytes"/>), bottom and top level.</param>
public readonly record struct RayTracingStats(int BlasBuilt, long BlasTriangles, int BlasDeferred, int TlasInstances, int TlasActive, ulong StructureBytes);

/// <summary>
/// The ray tracing state of a <see cref="SceneRenderer"/>: the top-level acceleration structure of each frame slot, and the bottom-level structures that are to be built this frame. The bottom-level structures
/// themselves belong to their <see cref="GpuModel"/> (they live and die with it); this class decides which of them to make now, under a budget, and gives the passes what they build.
/// </summary>
internal sealed class RayTracingScene : IDisposable
{
    /// <summary>The most triangles of new bottom-level structures one frame records, so that a scene that loads many meshes at once spreads the building over frames instead of stalling one. (A single mesh bigger than this is still built, alone.)</summary>
    public const long DefaultTrianglesPerFrame = 1 << 20;

    /// <summary>The fewest instances a top-level structure is made for.</summary>
    private const uint MinimumInstances = 256;

    private readonly GraphicsDevice _device;
    private readonly AccelerationStructure?[] _tlas;
    private readonly uint[] _capacity;
    private readonly List<BlasBuild> _pending = [];
    private long _pendingTriangles;
    private int _deferred;

    public RayTracingScene(GraphicsDevice device, int framesInFlight)
    {
        _device = device;
        _tlas = new AccelerationStructure?[framesInFlight];
        _capacity = new uint[framesInFlight];
    }

    /// <summary>How many triangles of new bottom-level structures a frame may build (tests lower it).</summary>
    public long TrianglesPerFrame { get; set; } = DefaultTrianglesPerFrame;

    /// <summary>The bottom-level structures to build this frame, with no scratch address yet.</summary>
    public List<BlasBuild> Pending => _pending;

    public int Deferred => _deferred;

    public long PendingTriangles => _pendingTriangles;

    /// <summary>The top-level structure of a frame slot, null before the slot has had a frame with instances.</summary>
    public AccelerationStructure? Tlas(int slot) => _tlas[slot];

    /// <summary>Starts a frame: the structures of the one before were recorded.</summary>
    public void BeginFrame()
    {
        _pending.Clear();
        _pendingTriangles = 0;
        _deferred = 0;
    }

    /// <summary>
    /// The address of the bottom-level structure of mesh instance <paramref name="node"/> of <paramref name="model"/>, making it (to be built this frame) when the model has none yet and the frame's budget allows.
    /// 0 when it has none: the mesh has no triangles, or the budget is spent and the instance stays out of the top-level structure until a frame has room.
    /// </summary>
    public ulong BlasAddress(GpuModel model, int node)
    {
        if (model.BlasOf(node) is { } existing)
        {
            return existing.Address;
        }

        uint triangles = model.Nodes[node].IndexCount / 3;
        if (triangles == 0 || model.Nodes[node].VertexCount == 0)
        {
            return 0;
        }

        // The first mesh of a frame is always built, so that a mesh bigger than the budget still gets its turn.
        if (_pending.Count > 0 && _pendingTriangles + triangles > TrianglesPerFrame)
        {
            _deferred++;
            return 0;
        }

        AccelerationStructure blas = model.CreateBlas(node, out TriangleGeometry geometry, out bool isNew);
        if (isNew)
        {
            _pending.Add(new BlasBuild(blas, geometry, 0));
            _pendingTriangles += triangles;
        }

        return blas.Address;
    }

    /// <summary>The scratch memory the pending builds need, each range starting at a multiple of the device's alignment, and the offset of each.</summary>
    public ulong ScratchLayout(Span<ulong> offsets)
    {
        ulong alignment = _device.AccelerationStructureScratchAlignment;
        ulong cursor = 0;
        for (int i = 0; i < _pending.Count; i++)
        {
            offsets[i] = cursor;
            cursor += (_pending[i].Structure.BuildScratchBytes + alignment - 1) / alignment * alignment;
        }

        return cursor;
    }

    /// <summary>
    /// The top-level structure of <paramref name="slot"/>, made (or made again, bigger, the old one going to <paramref name="frame"/> to be freed once the GPU is done with it) to hold <paramref name="instances"/>.
    /// Sized to a power of two, with room to shrink: a scene that gains and loses a few instances does not rebuild the structure's memory every frame.
    /// </summary>
    public AccelerationStructure PrepareTlas(Frame frame, int slot, int instances)
    {
        uint needed = (uint)Math.Max(1, instances);
        AccelerationStructure? tlas = _tlas[slot];
        if (tlas is null || _capacity[slot] < needed || _capacity[slot] > Math.Max(MinimumInstances, needed) * 4)
        {
            if (tlas is not null)
            {
                frame.Defer(tlas);
            }

            _capacity[slot] = BitOperations.RoundUpToPowerOf2(Math.Max(needed, MinimumInstances));
            tlas = _tlas[slot] = _device.CreateTlas(_capacity[slot], $"TLAS {slot}");
        }

        return tlas;
    }

    /// <summary>Gives the top-level structures up (to <paramref name="frame"/>, which frees them when the GPU is done with them).</summary>
    public void Release(Frame frame)
    {
        for (int i = 0; i < _tlas.Length; i++)
        {
            if (_tlas[i] is { } tlas)
            {
                frame.Defer(tlas);
                _tlas[i] = null;
                _capacity[i] = 0;
            }
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < _tlas.Length; i++)
        {
            _tlas[i]?.Dispose();
            _tlas[i] = null;
        }
    }

    /// <summary>Whether any top-level structure exists (the renderer made one and has not released them).</summary>
    public bool HasStructures
    {
        get
        {
            foreach (AccelerationStructure? tlas in _tlas)
            {
                if (tlas is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
