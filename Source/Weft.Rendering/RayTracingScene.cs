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
/// <param name="BlasUpdated">The bottom-level structures of skinned meshes that were refitted to this frame's vertices (<see cref="BlasBuild.Update"/>); the ones made or rebuilt from scratch are in <paramref name="BlasBuilt"/>.</param>
/// <param name="SkinnedBlas">The bottom-level structures the skinned meshes of the frame have, refitted or built.</param>
/// <param name="TerrainBlasBuilt">The bottom-level structures of terrain tiles built this frame (also counted in <paramref name="BlasBuilt"/>).</param>
/// <param name="TerrainTiles">The terrain tiles that are instances of the top-level structure.</param>
public readonly record struct RayTracingStats(int BlasBuilt, long BlasTriangles, int BlasDeferred, int TlasInstances, int TlasActive, ulong StructureBytes, int BlasUpdated = 0, int SkinnedBlas = 0, int TerrainBlasBuilt = 0, int TerrainTiles = 0);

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
    private readonly List<BlasBuild> _skinnedPending = [];
    private readonly Dictionary<(ulong Placement, int Node), SkinnedBlas> _skinned = [];
    private readonly List<(ulong Placement, int Node)> _gone = [];
    private long _pendingTriangles;
    private int _deferred;
    private int _skinnedUpdated;
    private int _skinnedRebuilt;
    private long _frameNumber;

    public RayTracingScene(GraphicsDevice device, int framesInFlight)
    {
        _device = device;
        _tlas = new AccelerationStructure?[framesInFlight];
        _capacity = new uint[framesInFlight];
    }

    /// <summary>How many triangles of new bottom-level structures a frame may build (tests lower it).</summary>
    public long TrianglesPerFrame { get; set; } = DefaultTrianglesPerFrame;

    /// <summary>
    /// How many frames a skinned mesh's bottom-level structure is refitted before it is built from scratch again. A refit keeps the shape of the tree the first build made, so the more the vertices move from that pose, the
    /// slower a ray finds its way through it; a build from scratch costs a few times a refit, and once in this many frames it is not noticed.
    /// </summary>
    public const int SkinnedRebuildInterval = 64;

    /// <summary>The bottom-level structures to build this frame, with no scratch address yet.</summary>
    public List<BlasBuild> Pending => _pending;

    /// <summary>The bottom-level structures of the skinned meshes to build or refit this frame (after the skinning pass wrote their vertices), with no scratch address yet.</summary>
    public List<BlasBuild> SkinnedPending => _skinnedPending;

    /// <summary>How many of <see cref="SkinnedPending"/> are refits.</summary>
    public int SkinnedUpdated => _skinnedUpdated;

    /// <summary>How many of <see cref="SkinnedPending"/> are builds from scratch.</summary>
    public int SkinnedRebuilt => _skinnedRebuilt;

    /// <summary>How many skinned meshes have a bottom-level structure (the ones that were drawn in the last frame).</summary>
    public int SkinnedCount => _skinned.Count;

    /// <summary>One skinned mesh instance's structure, and what it was made for.</summary>
    private sealed class SkinnedBlas(AccelerationStructure structure, GpuModel model, uint firstIndex, uint vertexCount, uint indexCount)
    {
        public AccelerationStructure Structure { get; } = structure;

        public GpuModel Model { get; } = model;

        public uint FirstIndex { get; } = firstIndex;

        public uint VertexCount { get; } = vertexCount;

        public uint IndexCount { get; } = indexCount;

        public long Seen { get; set; }

        public int Age { get; set; }
    }

    public int Deferred => _deferred;

    public long PendingTriangles => _pendingTriangles;

    /// <summary>The top-level structure of a frame slot, null before the slot has had a frame with instances.</summary>
    public AccelerationStructure? Tlas(int slot) => _tlas[slot];

    /// <summary>Starts a frame: the structures of the one before were recorded.</summary>
    public void BeginFrame()
    {
        _pending.Clear();
        _skinnedPending.Clear();
        _pendingTriangles = 0;
        _deferred = 0;
        _skinnedUpdated = 0;
        _skinnedRebuilt = 0;
        _frameNumber++;
    }

    /// <summary>
    /// The address of the bottom-level structure of a skinned mesh instance, to be built or refitted this frame from <paramref name="geometry"/> (its vertices are this frame's skinned ones: they exist once the
    /// skinning pass has run, which the build is ordered after). An instance is known by <paramref name="placement"/> (the entity, or the scene) and <paramref name="node"/>: it keeps its structure from one frame
    /// to the next, and the structure is refitted each frame (<see cref="SkinnedRebuildInterval"/>), unless the mesh changed (another model, another number of vertices or triangles), when a new one replaces it. A structure
    /// whose instance was not asked for in a frame is freed by <see cref="EndFrame"/>. The first structure of a mesh is always made, whatever the frame's budget: a character that cast no shadow for a few frames would flash.
    /// </summary>
    public ulong SkinnedBlasAddress(Frame frame, ulong placement, int node, GpuModel model, in TriangleGeometry geometry)
    {
        uint firstIndex = model.Nodes[node].FirstIndex;
        var key = (placement, node);
        bool update = false;
        if (_skinned.TryGetValue(key, out SkinnedBlas? entry))
        {
            if (entry.Model == model && entry.FirstIndex == firstIndex && entry.VertexCount == geometry.VertexCount && entry.IndexCount == geometry.IndexCount)
            {
                update = ++entry.Age < SkinnedRebuildInterval;
                if (!update)
                {
                    entry.Age = 0;
                }
            }
            else
            {
                frame.Defer(entry.Structure);
                entry = null;
            }
        }

        if (entry is null)
        {
            entry = new SkinnedBlas(_device.CreateBlas(geometry, "Skinned BLAS " + model.Name, allowUpdate: true), model, firstIndex, geometry.VertexCount, geometry.IndexCount);
            _skinned[key] = entry;
        }

        entry.Seen = _frameNumber;
        _skinnedPending.Add(new BlasBuild(entry.Structure, geometry, 0, update));
        if (update)
        {
            _skinnedUpdated++;
        }
        else
        {
            _skinnedRebuilt++;
        }

        return entry.Structure.Address;
    }

    /// <summary>Ends the frame's gathering: the structures of the skinned meshes that were not drawn this frame go to <paramref name="frame"/> to be freed once the GPU is done with them.</summary>
    public void EndFrame(Frame frame)
    {
        _gone.Clear();
        foreach (KeyValuePair<(ulong Placement, int Node), SkinnedBlas> pair in _skinned)
        {
            if (pair.Value.Seen != _frameNumber)
            {
                _gone.Add(pair.Key);
            }
        }

        foreach ((ulong Placement, int Node) key in _gone)
        {
            frame.Defer(_skinned[key].Structure);
            _skinned.Remove(key);
        }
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

    /// <summary>Whether this frame's budget has room for a structure of <paramref name="triangles"/> triangles; when it has not, it counts as deferred. The first of a frame always has room.</summary>
    public bool HasBudget(long triangles)
    {
        if (_pending.Count > 0 && _pendingTriangles + triangles > TrianglesPerFrame)
        {
            _deferred++;
            return false;
        }

        return true;
    }

    /// <summary>Queues a structure made by the caller (a terrain's tile) to be built this frame.</summary>
    public void AddBuild(AccelerationStructure structure, in TriangleGeometry geometry)
    {
        _pending.Add(new BlasBuild(structure, geometry, 0));
        _pendingTriangles += geometry.IndexCount / 3;
    }

    /// <summary>The scratch memory of <paramref name="builds"/> (a refit needs <see cref="AccelerationStructure.UpdateScratchBytes"/>, a build <see cref="AccelerationStructure.BuildScratchBytes"/>), each range starting at a multiple of the device's alignment, and the offset of each.</summary>
    public ulong ScratchLayout(List<BlasBuild> builds, Span<ulong> offsets)
    {
        ulong alignment = _device.AccelerationStructureScratchAlignment;
        ulong cursor = 0;
        for (int i = 0; i < builds.Count; i++)
        {
            offsets[i] = cursor;
            ulong bytes = builds[i].Update ? builds[i].Structure.UpdateScratchBytes : builds[i].Structure.BuildScratchBytes;
            cursor += (bytes + alignment - 1) / alignment * alignment;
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

    /// <summary>Gives the top-level structures, and those of the skinned meshes, up (to <paramref name="frame"/>, which frees them when the GPU is done with them).</summary>
    public void Release(Frame frame)
    {
        foreach (SkinnedBlas skinned in _skinned.Values)
        {
            frame.Defer(skinned.Structure);
        }

        _skinned.Clear();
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
        foreach (SkinnedBlas skinned in _skinned.Values)
        {
            skinned.Structure.Dispose();
        }

        _skinned.Clear();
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

            return _skinned.Count > 0;
        }
    }
}
